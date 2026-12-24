using System.Net;
using System.Security.Authentication;

namespace MySqlConnector.Tests;

public class ConnectionSettingsTests
{
	[Fact]
	public void CloneWithIPAddressCopiesSettings()
	{
		// the connection that's opened to cancel a query must use the same TLS settings as the connection it was cloned from
		var settings = new ConnectionSettings(new MySqlConnectionStringBuilder("Server=example.com;TlsVersion=TLS 1.2;CancellationTimeout=5"));
		var clone = settings.CloneWith(IPAddress.Loopback);
		Assert.Equal(SslProtocols.Tls12, clone.TlsVersions);
		Assert.Equal(5, clone.CancellationTimeout);
	}

#if NET
	[Fact]
	public void CloneWithHostCopiesTlsCipherSuites()
	{
		var settings = new ConnectionSettings(new MySqlConnectionStringBuilder("Server=example.com;TlsCipherSuites=TLS_AES_256_GCM_SHA384"));
		var clone = settings.CloneWith("redirected.example.com", 3307, "user");
		Assert.Equal(settings.TlsCipherSuites, clone.TlsCipherSuites);
		Assert.NotNull(clone.TlsCipherSuites);
	}
#endif
}
