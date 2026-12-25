using System.IO;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MySqlConnector.Protocol;
using MySqlConnector.Tests.Fakes;
using MySqlConnector.Utilities;

namespace MySqlConnector.Tests;

public class SslSecurityTests
{
	[Theory]
	[InlineData(ServerSession.TestHostNameTreatedAsRemote)]
	[InlineData("127.0.0.1")] // a loopback connection isn't exempt when certificate validation was requested
	public async Task DoesNotSendCleartextPasswordToServerWithUnverifiedCertificate(string hostName)
	{
		// skip this test on Windows CI builds because it fails for as-yet-unknown reasons
		if (Utility.IsWindows() && SkipCITheoryAttribute.IsCiBuild)
			return;

		// Regression test for GHSA-473q-m89c-ghf8.
		// With SslMode=VerifyCA/VerifyFull and DeferCertificateValidation=true, MySqlConnector defers TLS certificate validation
		// until after authentication (to support MariaDB "zero-configuration TLS", where a self-signed certificate is
		// validated via a fingerprint derived from the password). A man-in-the-middle can complete the TLS handshake
		// with any self-signed certificate and then request cleartext-password authentication; the client must not
		// send the password before the certificate has been verified, or the MitM captures it in the clear.
		using var certificate = CreateSelfSignedCertificate();
		using var server = new TlsAuthServer(certificate, authSwitchPluginName: "mysql_clear_password");
		var csb = new MySqlConnectionStringBuilder
		{
			Server = hostName,
			Port = (uint) server.Port,
			UserID = "root",
			Password = "S3cr3t-Pa55word!",
			SslMode = MySqlSslMode.VerifyFull,
			DeferCertificateValidation = true,
			TlsVersion = "TLS 1.2",
			Pooling = false,
			ConnectionTimeout = 15,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);

		// opening the connection should fail, but this can be because FakeMySqlServer doesn't implement the full protocol so wait for the client's response to be captured
		await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
		var finished = await Task.WhenAny(server.AuthSwitchResponse, Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
		Assert.True(finished == server.AuthSwitchResponse, "the fake server never reached the cleartext-password auth switch");

		// the password should not be leaked
		var passwordResponse = await server.AuthSwitchResponse;
		Assert.NotEqual(passwordResponse, Encoding.UTF8.GetBytes(csb.Password + "\0"));
	}

	[Theory]
	[InlineData(false, "mysql_native_password", "S3cr3t-Pa55word!")] // the certificate is validated during the TLS handshake by default
	[InlineData(true, "caching_sha2_password", "S3cr3t-Pa55word!")] // the server's authentication method can't validate the certificate
	[InlineData(true, "mysql_native_password", "")] // there is no password to validate the certificate with
	public async Task DoesNotSendHandshakeResponseToServerWithUnverifiableCertificate(bool deferCertificateValidation, string authPluginName, string password)
	{
		// The server's certificate can only be validated after authentication (see above) if that is enabled and the hash in the server's OK packet
		// can be checked. Otherwise, the client must not send its handshake response, which a man-in-the-middle could relay
		// to the real server to authenticate as the user.
		using var certificate = CreateSelfSignedCertificate();
		using var server = new TlsAuthServer(certificate, authPluginName: authPluginName);
		using var connection = new MySqlConnection(CreateConnectionStringBuilder(server.Port, password, deferCertificateValidation).ConnectionString);
		await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
		Assert.Null(await server.HandshakeResponse);
	}

	[Fact]
	public async Task DoesNotRespondToAuthSwitchFromServerWithUnverifiableCertificate()
	{
		// as above, but the server requests an authentication method that can't validate the certificate after the handshake response is sent
		using var certificate = CreateSelfSignedCertificate();
		using var server = new TlsAuthServer(certificate, authSwitchPluginName: "caching_sha2_password");
		using var connection = new MySqlConnection(CreateConnectionStringBuilder(server.Port, "S3cr3t-Pa55word!", deferCertificateValidation: true).ConnectionString);
		await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
		Assert.NotNull(await server.HandshakeResponse);
		Assert.Null(await server.AuthSwitchResponse);
	}

	[Fact]
	public async Task DoesNotUseIntegratedAuthenticationWhenPasswordIsSpecified()
	{
		// a server (or man-in-the-middle) must not be able to make a client that was configured with a password authenticate as the current OS user
		using var certificate = CreateSelfSignedCertificate();
		using var server = new TlsAuthServer(
			certificate,
			authSwitchPluginName: "auth_gssapi_client",
			authSwitchData: Encoding.UTF8.GetBytes("HTTP/other-server.example.com"));
		var csb = CreateConnectionStringBuilder(server.Port, "S3cr3t-Pa55word!", deferCertificateValidation: false);
		csb.SslMode = MySqlSslMode.Required;
		using var connection = new MySqlConnection(csb.ConnectionString);
		await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));

		// the client closes the connection (with COM_QUIT) instead of sending a security token
		var authSwitchResponse = await server.AuthSwitchResponse;
		Assert.Equal([(byte) CommandKind.Quit], authSwitchResponse);
	}

	[Fact]
	public async Task RejectsOversizedAuthSwitchNonce()
	{
		// the nonce in an auth switch request must not be used to size a stack allocation, which would overflow the stack
		using var certificate = CreateSelfSignedCertificate();
		using var server = new TlsAuthServer(
			certificate,
			authSwitchPluginName: "caching_sha2_password",
			authSwitchData: new byte[8 * 1024 * 1024]);
		var csb = CreateConnectionStringBuilder(server.Port, "S3cr3t-Pa55word!", deferCertificateValidation: false);
		csb.SslMode = MySqlSslMode.Required;
		using var connection = new MySqlConnection(csb.ConnectionString);
		await Assert.ThrowsAsync<FormatException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ConnectionTimeoutAppliesAfterTlsHandshake(bool isAsync)
	{
		// the connection timeout must still be in effect once the connection has been upgraded to TLS
		using var certificate = CreateSelfSignedCertificate();
		using var server = new TlsAuthServer(certificate, stallAfterHandshakeResponse: true);
		var csb = CreateConnectionStringBuilder(server.Port, "S3cr3t-Pa55word!", deferCertificateValidation: false);
		csb.SslMode = MySqlSslMode.Required;
		csb.ConnectionTimeout = 2;
		using var connection = new MySqlConnection(csb.ConnectionString);
		var openTask = isAsync ? connection.OpenAsync(TestContext.Current.CancellationToken) : Task.Run(connection.Open, TestContext.Current.CancellationToken);
		var finished = await Task.WhenAny(openTask, Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
		Assert.True(finished == openTask, "the connection timeout didn't expire");
		var exception = await Assert.ThrowsAsync<MySqlException>(() => openTask);
		Assert.Equal(MySqlErrorCode.UnableToConnectToHost, exception.ErrorCode);
	}

	private static MySqlConnectionStringBuilder CreateConnectionStringBuilder(int port, string password, bool deferCertificateValidation) =>
		new()
		{
			Server = "127.0.0.1", // not TestHostNameTreatedAsRemote, which Windows CI builds can't connect to
			Port = (uint) port,
			UserID = "root",
			Password = password,
			SslMode = MySqlSslMode.VerifyFull,
			DeferCertificateValidation = deferCertificateValidation,
			TlsVersion = "TLS 1.2",
			Pooling = false,
			ConnectionTimeout = 15,
		};

	private static X509Certificate2 CreateSelfSignedCertificate()
	{
		using var rsa = RSA.Create(2048);
		var request = new CertificateRequest("CN=FakeMySqlServer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

		// Re-import via PKCS#12 so the private key is in a form usable for server-side TLS on every platform; in
		// particular, Windows/SChannel cannot use the ephemeral key produced by CreateSelfSigned directly.
		var pkcs12 = certificate.Export(X509ContentType.Pkcs12);
#if NET9_0_OR_GREATER
		return X509CertificateLoader.LoadPkcs12(pkcs12, null);
#else
		return new X509Certificate2(pkcs12);
#endif
	}

	// Emulates a (potentially malicious) server that supports TLS. This implements just enough of the protocol to
	// complete a TLS handshake and then (optionally) request a different authentication method, in order to verify what
	// the client will send to a server whose certificate it hasn't verified; see GHSA-473q-m89c-ghf8.
	private sealed class TlsAuthServer : IDisposable
	{
		// authSwitchPluginName: when set, the server requests a switch to this authentication method (sending authSwitchData) after it
		// receives the client's handshake response, then records what the client sends in response (see AuthSwitchResponse).
		// stallAfterHandshakeResponse: when true, the server never replies to the client's handshake response.
		public TlsAuthServer(X509Certificate2 certificate, string authPluginName = "mysql_native_password", string authSwitchPluginName = null,
			byte[] authSwitchData = null, bool stallAfterHandshakeResponse = false)
		{
			m_authSwitchPluginName = authSwitchPluginName;
			m_authSwitchData = authSwitchData ?? new byte[20];
			m_stallAfterHandshakeResponse = stallAfterHandshakeResponse;
			m_handshakeResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
			m_authSwitchResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
			m_server = new()
			{
				ServerCertificate = certificate,
				AuthPluginName = authPluginName,
				HandshakeHandler = HandshakeAsync,
			};
			m_server.Start();
		}

		public int Port => m_server.Port;

		// Completes with the handshake response the client sends after the TLS handshake, or with null if the client closed the
		// connection instead (e.g., because it rejected the server's certificate).
		public Task<byte[]> HandshakeResponse => m_handshakeResponse.Task;

		// Completes with the payload the client sends in response to the auth switch request, or with null if the client refused
		// to respond and closed the connection instead.
		public Task<byte[]> AuthSwitchResponse => m_authSwitchResponse.Task;

		public void Dispose() => m_server.Dispose();

		private async Task HandshakeAsync(FakeMySqlServerConnection connection, CancellationToken token)
		{
			try
			{
				// A client that doesn't trust the server's certificate closes the connection instead of sending a response; this is recorded as null.
				byte[] handshakeResponse = null;
				byte[] authSwitchResponse = null;
				try
				{
					// perform the server side of the TLS handshake, after which the client sends its real handshake response (encrypted)
					await connection.SendAsync(connection.CreateInitialHandshake(), token);
					handshakeResponse = await connection.ReadHandshakeResponseAsync(token);

					if (m_stallAfterHandshakeResponse)
						await Task.Delay(Timeout.Infinite, token);

					if (m_authSwitchPluginName is not null)
					{
						// request a switch to a different authentication method and read the client's response
						await connection.SendAsync(ServerPayload.AuthSwitchRequest(m_authSwitchPluginName, m_authSwitchData), token);
						authSwitchResponse = await connection.ReadPayloadAsync(token);
					}
				}
				catch (Exception ex) when (ex is EndOfStreamException or IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
				{
				}

				m_handshakeResponse.TrySetResult(handshakeResponse);
				m_authSwitchResponse.TrySetResult(authSwitchResponse);
			}
			catch (Exception ex)
			{
				m_handshakeResponse.TrySetException(ex);
				m_authSwitchResponse.TrySetException(ex);
			}

			connection.Disconnect();
		}

		private readonly FakeMySqlServer m_server;
		private readonly string m_authSwitchPluginName;
		private readonly byte[] m_authSwitchData;
		private readonly bool m_stallAfterHandshakeResponse;
		private readonly TaskCompletionSource<byte[]> m_handshakeResponse;
		private readonly TaskCompletionSource<byte[]> m_authSwitchResponse;
	}
}
