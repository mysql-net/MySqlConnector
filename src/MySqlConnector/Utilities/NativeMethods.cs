using System.Runtime.InteropServices;

namespace MySqlConnector.Utilities;

internal static unsafe class NativeMethods
{
	// 'chainContext' is a PCCERT_CHAIN_CONTEXT; any errors in it (other than its end certificate not being valid for 'hostName') are ignored.
	public static bool IsCertificateValidForHostName(IntPtr chainContext, string hostName)
	{
		fixed (char* hostNamePtr = hostName)
		{
			var sslPolicy = new SSL_EXTRA_CERT_CHAIN_POLICY_PARA
			{
				cbSize = (uint) sizeof(SSL_EXTRA_CERT_CHAIN_POLICY_PARA),
				dwAuthType = AUTHTYPE_SERVER,
				pwszServerName = hostNamePtr,
			};
			var policy = new CERT_CHAIN_POLICY_PARA
			{
				cbSize = (uint) sizeof(CERT_CHAIN_POLICY_PARA),
				dwFlags = CERT_CHAIN_POLICY_IGNORE_ALL & ~CERT_CHAIN_POLICY_IGNORE_INVALID_NAME_FLAG,
				pvExtraPolicyPara = &sslPolicy,
			};
			var status = new CERT_CHAIN_POLICY_STATUS { cbSize = (uint) sizeof(CERT_CHAIN_POLICY_STATUS) };
			return CertVerifyCertificateChainPolicy((IntPtr) CERT_CHAIN_POLICY_SSL, chainContext, &policy, &status) != 0 && status.dwError == 0;
		}
	}

	[DllImport("crypt32.dll", ExactSpelling = true)]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static extern int CertVerifyCertificateChainPolicy(IntPtr pszPolicyOID, IntPtr pChainContext, CERT_CHAIN_POLICY_PARA* pPolicyPara, CERT_CHAIN_POLICY_STATUS* pPolicyStatus);

	[StructLayout(LayoutKind.Sequential)]
	private struct CERT_CHAIN_POLICY_PARA
	{
		public uint cbSize;
		public uint dwFlags;
		public void* pvExtraPolicyPara;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct CERT_CHAIN_POLICY_STATUS
	{
		public uint cbSize;
		public uint dwError;
		public int lChainIndex;
		public int lElementIndex;
		public void* pvExtraPolicyStatus;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SSL_EXTRA_CERT_CHAIN_POLICY_PARA
	{
		public uint cbSize;
		public uint dwAuthType;
		public uint fdwChecks;
		public char* pwszServerName;
	}

	private const int CERT_CHAIN_POLICY_SSL = 4;
	private const uint CERT_CHAIN_POLICY_IGNORE_ALL = 0xFFF;
	private const uint CERT_CHAIN_POLICY_IGNORE_INVALID_NAME_FLAG = 0x40;
	private const uint AUTHTYPE_SERVER = 2;
}
