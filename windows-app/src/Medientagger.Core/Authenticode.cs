using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Medientagger.Core;

/// <summary>
/// Result of <see cref="Authenticode.Check"/>: <see cref="Status"/> 0 = Windows trusts the embedded signature (whole
/// chain, revocation checked when asked); <see cref="Organization"/> = O= of the certificate that signed it.
/// </summary>
public sealed record SignatureCheck(int Status, string? Organization, string? Subject)
{
    public bool Valid => Status == 0;

    public override string ToString() => Valid ? $"valid, signed by {Subject}" : $"not valid (0x{Status:X8})";
}

/// <summary>
/// Checks the Authenticode signature embedded in a downloaded installer with Windows (WinVerifyTrust, like Ollama's own
/// updater) and reads the signer from the very signature Windows verified (not from a second parse of the file).
/// Catalog-signed system files count as unsigned here - an installer always carries its own signature.
/// </summary>
public static class Authenticode
{
    /// <summary>The file is validly signed by exactly this organization (O= of the signing certificate).</summary>
    public static bool IsSignedBy(string path, string organization, bool checkRevocation = true) =>
        Check(path, checkRevocation) is { Valid: true } c && string.Equals(c.Organization, organization, StringComparison.Ordinal);

    public static SignatureCheck Check(string path, bool checkRevocation = true)
    {
        var full = Path.GetFullPath(path);
        var pathPtr = Marshal.StringToHGlobalUni(full);
        var fileInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(new WinTrustFileInfo
            {
                CbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                FilePath = pathPtr,
            }, fileInfo, false);
            var data = new WinTrustData
            {
                CbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                UiChoice = 2, // WTD_UI_NONE
                RevocationChecks = checkRevocation ? 1u : 0u, // WTD_REVOKE_WHOLECHAIN / WTD_REVOKE_NONE
                UnionChoice = 1, // WTD_CHOICE_FILE
                File = fileInfo,
                StateAction = 1, // WTD_STATEACTION_VERIFY: keep the state to read the signer
                ProvFlags = checkRevocation ? 0x80u : 0u, // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            var action = GenericVerifyV2;
            var status = WinVerifyTrust(NoWindow, ref action, ref data);
            try
            {
                if (status != 0)
                {
                    return new SignatureCheck(status, null, null);
                }
                using var cert = Signer(data.StateData);
                return cert is null
                    ? new SignatureCheck(unchecked((int)0x800B0100), null, null) // TRUST_E_NOSIGNATURE: no signer to name
                    : new SignatureCheck(0, Organization(cert), cert.Subject);
            }
            finally
            {
                data.StateAction = 2; // WTD_STATEACTION_CLOSE
                _ = WinVerifyTrust(NoWindow, ref action, ref data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfo);
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    /// <summary>The certificate of the first signer of the verified signature (null if Windows reports none).</summary>
    private static X509Certificate2? Signer(IntPtr stateData)
    {
        var provData = WTHelperProvDataFromStateData(stateData);
        if (provData == IntPtr.Zero)
        {
            return null;
        }
        var signer = WTHelperGetProvSignerFromChain(provData, 0, false, 0);
        if (signer == IntPtr.Zero)
        {
            return null;
        }
        // CRYPT_PROVIDER_SGNR: DWORD cbStruct; FILETIME sftVerifyAsOf; DWORD csCertChain; CRYPT_PROVIDER_CERT* pasCertChain
        var chainLength = Marshal.ReadInt32(signer, 12);
        var chain = Marshal.ReadIntPtr(signer, 16);
        if (chainLength < 1 || chain == IntPtr.Zero)
        {
            return null;
        }
        // CRYPT_PROVIDER_CERT: DWORD cbStruct; PCCERT_CONTEXT pCert (pointer-aligned)
        var context = Marshal.ReadIntPtr(chain, IntPtr.Size);
        return context == IntPtr.Zero ? null : new X509Certificate2(context); // copies the context
    }

    private static string? Organization(X509Certificate2 cert) =>
        cert.SubjectName.EnumerateRelativeDistinguishedNames()
            .Where(n => n.GetSingleElementType().Value == "2.5.4.10") // O
            .Select(n => n.GetSingleElementValue())
            .FirstOrDefault();

    private static readonly IntPtr NoWindow = new(-1); // INVALID_HANDLE_VALUE: no interactive user

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint CbStruct;
        public IntPtr FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint CbStruct;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProvFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provData, int signerIndex, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, int counterSignerIndex);
}
