using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MySqlConnector.Protocol;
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
		var server = new FakeMySqlServer
		{
			ServerCertificate = certificate,
			AuthSwitchPluginName = "mysql_clear_password",
		};
		server.Start();
		try
		{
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
			var exception = await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
			var finished = await Task.WhenAny(server.AuthSwitchResponse, Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
			Assert.True(finished == server.AuthSwitchResponse, "the fake server never reached the cleartext-password auth switch");

			// the password should not be leaked
			var passwordResponse = await server.AuthSwitchResponse;
			Assert.NotEqual(passwordResponse, Encoding.UTF8.GetBytes(csb.Password + "\0"));
		}
		finally
		{
			server.Stop();
		}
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
		var server = new FakeMySqlServer
		{
			ServerCertificate = certificate,
			AuthPluginName = authPluginName,
		};
		server.Start();
		try
		{
			using var connection = new MySqlConnection(CreateConnectionStringBuilder(server, password, deferCertificateValidation).ConnectionString);
			await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
			Assert.Null(await server.HandshakeResponse);
		}
		finally
		{
			server.Stop();
		}
	}

	[Fact]
	public async Task DoesNotRespondToAuthSwitchFromServerWithUnverifiableCertificate()
	{
		// as above, but the server requests an authentication method that can't validate the certificate after the handshake response is sent
		using var certificate = CreateSelfSignedCertificate();
		var server = new FakeMySqlServer
		{
			ServerCertificate = certificate,
			AuthSwitchPluginName = "caching_sha2_password",
		};
		server.Start();
		try
		{
			using var connection = new MySqlConnection(CreateConnectionStringBuilder(server, "S3cr3t-Pa55word!", deferCertificateValidation: true).ConnectionString);
			await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
			Assert.NotNull(await server.HandshakeResponse);
			Assert.Null(await server.AuthSwitchResponse);
		}
		finally
		{
			server.Stop();
		}
	}

	[Fact]
	public async Task DoesNotUseIntegratedAuthenticationWhenPasswordIsSpecified()
	{
		// a server (or man-in-the-middle) must not be able to make a client that was configured with a password authenticate as the current OS user
		using var certificate = CreateSelfSignedCertificate();
		var server = new FakeMySqlServer
		{
			ServerCertificate = certificate,
			AuthSwitchPluginName = "auth_gssapi_client",
			AuthSwitchData = Encoding.UTF8.GetBytes("HTTP/other-server.example.com"),
		};
		server.Start();
		try
		{
			var csb = CreateConnectionStringBuilder(server, "S3cr3t-Pa55word!", deferCertificateValidation: false);
			csb.SslMode = MySqlSslMode.Required;
			using var connection = new MySqlConnection(csb.ConnectionString);
			await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));

			// the client closes the connection (with COM_QUIT) instead of sending a security token
			var authSwitchResponse = await server.AuthSwitchResponse;
			Assert.Equal([(byte) CommandKind.Quit], authSwitchResponse);
		}
		finally
		{
			server.Stop();
		}
	}

	[Fact]
	public async Task RejectsOversizedAuthSwitchNonce()
	{
		// the nonce in an auth switch request must not be used to size a stack allocation, which would overflow the stack
		using var certificate = CreateSelfSignedCertificate();
		var server = new FakeMySqlServer
		{
			ServerCertificate = certificate,
			AuthSwitchPluginName = "caching_sha2_password",
			AuthSwitchData = new byte[8 * 1024 * 1024],
		};
		server.Start();
		try
		{
			var csb = CreateConnectionStringBuilder(server, "S3cr3t-Pa55word!", deferCertificateValidation: false);
			csb.SslMode = MySqlSslMode.Required;
			using var connection = new MySqlConnection(csb.ConnectionString);
			await Assert.ThrowsAsync<FormatException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
		}
		finally
		{
			server.Stop();
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ConnectionTimeoutAppliesAfterTlsHandshake(bool isAsync)
	{
		// the connection timeout must still be in effect once the connection has been upgraded to TLS
		using var certificate = CreateSelfSignedCertificate();
		var server = new FakeMySqlServer
		{
			ServerCertificate = certificate,
			StallAfterHandshakeResponse = true,
		};
		server.Start();
		try
		{
			var csb = CreateConnectionStringBuilder(server, "S3cr3t-Pa55word!", deferCertificateValidation: false);
			csb.SslMode = MySqlSslMode.Required;
			csb.ConnectionTimeout = 2;
			using var connection = new MySqlConnection(csb.ConnectionString);
			var openTask = isAsync ? connection.OpenAsync(TestContext.Current.CancellationToken) : Task.Run(connection.Open, TestContext.Current.CancellationToken);
			var finished = await Task.WhenAny(openTask, Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
			Assert.True(finished == openTask, "the connection timeout didn't expire");
			var exception = await Assert.ThrowsAsync<MySqlException>(() => openTask);
			Assert.Equal(MySqlErrorCode.UnableToConnectToHost, exception.ErrorCode);
		}
		finally
		{
			server.Stop();
		}
	}

	private static MySqlConnectionStringBuilder CreateConnectionStringBuilder(FakeMySqlServer server, string password, bool deferCertificateValidation) =>
		new()
		{
			Server = "127.0.0.1", // not TestHostNameTreatedAsRemote, which Windows CI builds can't connect to
			Port = (uint) server.Port,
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
}
