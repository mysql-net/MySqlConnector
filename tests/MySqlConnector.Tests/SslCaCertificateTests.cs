using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MySqlConnector.Utilities;

namespace MySqlConnector.Tests;

public class SslCaCertificateTests
{
	[Theory]
	[InlineData("leaf", "", "ca", true)]
	[InlineData("leaf", "ca", "ca", true)]
	[InlineData("leaf", "ca", "otherCa,ca", true)]
	[InlineData("leafViaIntermediate", "intermediate", "ca", true)]
	[InlineData("leafViaIntermediate", "intermediate,ca", "ca", true)]
	[InlineData("leafViaIntermediate", "", "intermediate,ca", true)]
	[InlineData("selfSigned", "", "selfSigned", true)]
	[InlineData("selfSigned", "", "ca", false)]
	[InlineData("leaf", "ca", "otherCa", false)]
	[InlineData("leafViaIntermediate", "intermediate", "intermediate", false)]
	[InlineData("forgedLeaf", "", "ca", false)]
	[InlineData("forgedLeaf", "ca", "ca", false)]
	[InlineData("expiredLeaf", "ca", "ca", false)]
	[InlineData("expiredLeafViaIntermediate", "intermediate", "ca", false)]
	[InlineData("leafBelowLeaf", "leaf,ca", "ca", false)]
	[InlineData("clientLeaf", "ca", "ca", false)]
	public void IsIssuedByCaCertificate(string certificate, string serverCertificates, string caCertificates, bool expected)
	{
		Assert.Equal(expected, ServerSession.IsIssuedByCaCertificate(s_certificates[certificate], GetCertificates(serverCertificates), GetCertificates(caCertificates), checkRevocation: false, hostName: null));

		// these CAs don't publish a CRL; an unknown revocation status doesn't cause the certificate to be rejected
		Assert.Equal(expected, ServerSession.IsIssuedByCaCertificate(s_certificates[certificate], GetCertificates(serverCertificates), GetCertificates(caCertificates), checkRevocation: true, hostName: null));
	}

	[Theory]
	[InlineData("localhost", true)]
	[InlineData("localhost.", true)]
	[InlineData("other.example", false)]
	public void IsIssuedByCaCertificateForHostName(string hostName, bool expected)
	{
		// On Windows, a CA certificate sent by the server that has the same name as the real CA (but didn't sign the server's certificate)
		// stops SslStream from reporting that the certificate is for a different host name.
		Assert.Equal(expected || !Utility.IsWindows(), ServerSession.IsIssuedByCaCertificate(s_certificates["leaf"], GetCertificates("lookalikeCa"), GetCertificates("ca"), checkRevocation: false, hostName));
	}

	private static X509Certificate2Collection GetCertificates(string names)
	{
		var certificates = new X509Certificate2Collection();
		foreach (var name in names.Split([','], StringSplitOptions.RemoveEmptyEntries))
			certificates.Add(s_certificates[name]);
		return certificates;
	}

	private static Dictionary<string, X509Certificate2> CreateCertificates()
	{
		var ca = Create("Test CA", null, isCa: true);
		var otherCa = Create("Other CA", null, isCa: true);
		var intermediate = Create("Test Intermediate CA", ca, isCa: true);
		var leaf = Create("localhost", ca);
		return new()
		{
			["ca"] = ca.Certificate,
			["otherCa"] = otherCa.Certificate,
			["lookalikeCa"] = Create("Test CA", null, isCa: true).Certificate,
			["intermediate"] = intermediate.Certificate,
			["leaf"] = leaf.Certificate,
			["leafViaIntermediate"] = Create("localhost", intermediate).Certificate,
			["selfSigned"] = Create("localhost", null).Certificate,
			["forgedLeaf"] = Create("localhost", (ca.Certificate, otherCa.Key)).Certificate, // names the CA as its issuer, but is signed with a different key
			["expiredLeaf"] = Create("localhost", ca, isExpired: true).Certificate,
			["expiredLeafViaIntermediate"] = Create("localhost", intermediate, isExpired: true).Certificate,
			["leafBelowLeaf"] = Create("localhost", leaf).Certificate, // issued by a certificate that isn't a CA
			["clientLeaf"] = Create("localhost", ca, enhancedKeyUsage: "1.3.6.1.5.5.7.3.2").Certificate, // only valid for client authentication
		};
	}

	private static (X509Certificate2 Certificate, RSA Key) Create(string commonName, (X509Certificate2 Certificate, RSA Key)? issuer, bool isCa = false, bool isExpired = false, string enhancedKeyUsage = null)
	{
		var key = RSA.Create(2048);
		var request = new CertificateRequest("CN=" + commonName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, false, 0, true));
		if (isCa)
			request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
		if (enhancedKeyUsage is not null)
			request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(enhancedKeyUsage)], false));

		var now = DateTimeOffset.UtcNow;
		if (issuer is not { } i)
			return (request.CreateSelfSigned(now.AddDays(-30), now.AddDays(30)), key);
		var serialNumber = new byte[8];
		using (var randomNumberGenerator = RandomNumberGenerator.Create())
			randomNumberGenerator.GetBytes(serialNumber);
		serialNumber[0] &= 0x7F;
		return (request.Create(i.Certificate.SubjectName, X509SignatureGenerator.CreateForRSA(i.Key, RSASignaturePadding.Pkcs1),
			now.AddDays(-20), isExpired ? now.AddDays(-2) : now.AddDays(20), serialNumber), key);
	}

	private static readonly Dictionary<string, X509Certificate2> s_certificates = CreateCertificates();
}
