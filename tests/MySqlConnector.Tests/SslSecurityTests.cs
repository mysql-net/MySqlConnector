using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MySqlConnector.Utilities;

namespace MySqlConnector.Tests;

public class SslSecurityTests
{
	[Fact]
	public async Task DoesNotSendCleartextPasswordToServerWithUnverifiedCertificate()
	{
		// skip this test on Windows CI builds because it fails for as-yet-unknown reasons
		if (Utility.IsWindows() && SkipCITheoryAttribute.IsCiBuild)
			return;

		// Regression test for GHSA-473q-m89c-ghf8.
		// With SslMode=VerifyCA/VerifyFull and no configured SslCa, MySqlConnector defers TLS certificate validation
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
				Server = ServerSession.TestHostNameTreatedAsRemote,
				Port = (uint) server.Port,
				UserID = "root",
				Password = "S3cr3t-Pa55word!",
				SslMode = MySqlSslMode.VerifyFull,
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
	[InlineData(true, "mysql_native_password", "S3cr3t-Pa55word!")] // SslCa is always enforced during the TLS handshake
	[InlineData(false, "caching_sha2_password", "S3cr3t-Pa55word!")] // the server's authentication method can't validate the certificate
	[InlineData(false, "mysql_native_password", "")] // there is no password to validate the certificate with
	public async Task DoesNotSendHandshakeResponseToServerWithUnverifiableCertificate(bool useSslCa, string authPluginName, string password)
	{
		// The server's certificate can only be validated after authentication (see above) if the hash in the server's OK packet
		// can be checked. Otherwise, the client must not send its handshake response, which a man-in-the-middle could relay
		// to the real server to authenticate as the user.
		using var certificate = CreateSelfSignedCertificate();
		using var caCertificate = CreateSelfSignedCertificate();
		var caCertificatePath = Path.GetTempFileName();
		File.WriteAllText(caCertificatePath, $"-----BEGIN CERTIFICATE-----\n{Convert.ToBase64String(caCertificate.RawData, Base64FormattingOptions.InsertLineBreaks)}\n-----END CERTIFICATE-----\n");
		var server = new FakeMySqlServer
		{
			ServerCertificate = certificate,
			AuthPluginName = authPluginName,
		};
		server.Start();
		try
		{
			var csb = CreateConnectionStringBuilder(server, password);
			if (useSslCa)
				csb.SslCa = caCertificatePath;
			using var connection = new MySqlConnection(csb.ConnectionString);
			await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
			Assert.Null(await server.HandshakeResponse);
		}
		finally
		{
			server.Stop();
			File.Delete(caCertificatePath);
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
			using var connection = new MySqlConnection(CreateConnectionStringBuilder(server, "S3cr3t-Pa55word!").ConnectionString);
			await Assert.ThrowsAsync<MySqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
			Assert.NotNull(await server.HandshakeResponse);
			Assert.Null(await server.AuthSwitchResponse);
		}
		finally
		{
			server.Stop();
		}
	}

	private static MySqlConnectionStringBuilder CreateConnectionStringBuilder(FakeMySqlServer server, string password) =>
		new()
		{
			Server = "127.0.0.1", // not TestHostNameTreatedAsRemote, which Windows CI builds can't connect to
			Port = (uint) server.Port,
			UserID = "root",
			Password = password,
			SslMode = MySqlSslMode.VerifyFull,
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
