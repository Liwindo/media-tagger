using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

public sealed class CredentialException(string message) : Exception(message);

/// <summary>Minimal secret store abstraction (Windows Credential Manager in production, fake in tests).</summary>
public interface ISecretStore
{
    void Write(string target, string secret);
    string? Read(string target);
    bool Delete(string target);

    /// <summary>Names of the stored entries starting with <paramref name="prefix"/> (case-insensitive) - never their secrets.</summary>
    IReadOnlyList<string> List(string prefix);
}

/// <summary>
/// API token storage, bound to the exact server URL: a config pointing to another server
/// simply finds no token there, so the token cannot leak to that server.
/// </summary>
public sealed partial class TokenVault(ISecretStore store)
{
    public const string TargetPrefix = "medientagger:";

    /// <summary>A token is "medientagger_" followed by 43 base64url characters.</summary>
    public static bool IsValidToken(string? token) => token is not null && TokenFormat().IsMatch(token);

    public void Store(Uri server, string token)
    {
        if (!IsValidToken(token))
        {
            throw new CredentialException("Token has the wrong format (expected medientagger_ + 43 characters)");
        }
        store.Write(Target(server), token);
    }

    public string? Load(Uri server)
    {
        var token = store.Read(Target(server));
        if (token is not null && !IsValidToken(token))
        {
            throw new CredentialException("Stored token is malformed - enter it again in the setup window");
        }
        return token;
    }

    public bool Delete(Uri server) => store.Delete(Target(server));

    /// <summary>
    /// Removes every token this program stored (uninstall without a known account). Reads only the entry names, never a
    /// token. Returns how many servers had one.
    /// </summary>
    public int DeleteAll()
    {
        var servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in store.List(TargetPrefix))
        {
            if (target.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase) && store.Delete(target))
            {
                servers.Add(target[TargetPrefix.Length..]);
            }
        }
        return servers.Count;
    }

    internal static string Target(Uri server) => TargetPrefix + server.ToString().TrimEnd('/').ToLowerInvariant();

    [GeneratedRegex(@"\Amedientagger_[A-Za-z0-9_-]{43}\z")]
    private static partial Regex TokenFormat();
}

/// <summary>Windows Credential Manager (generic credentials, DPAPI-protected, per user, not roaming).</summary>
public sealed class WindowsCredentialStore : ISecretStore
{
    public void Write(string target, string secret)
    {
        var blob = Encoding.Unicode.GetBytes(secret);
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var cred = new NativeMethods.Credential
            {
                Type = NativeMethods.CredTypeGeneric,
                TargetName = target,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = handle.AddrOfPinnedObject(),
                Persist = NativeMethods.CredPersistLocalMachine,
                UserName = "medientagger",
            };
            if (!NativeMethods.CredWrite(ref cred, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CredWrite failed");
            }
        }
        finally
        {
            Array.Clear(blob);
            handle.Free();
        }
    }

    public string? Read(string target)
    {
        if (!NativeMethods.CredRead(target, NativeMethods.CredTypeGeneric, 0, out var ptr))
        {
            var err = Marshal.GetLastWin32Error();
            return err == NativeMethods.ErrorNotFound ? null : throw new Win32Exception(err, "CredRead failed");
        }
        try
        {
            var cred = Marshal.PtrToStructure<NativeMethods.Credential>(ptr);
            return cred.CredentialBlobSize == 0 ? null : Marshal.PtrToStringUni(cred.CredentialBlob, (int)cred.CredentialBlobSize / 2);
        }
        finally
        {
            NativeMethods.CredFree(ptr);
        }
    }

    public bool Delete(string target)
    {
        if (NativeMethods.CredDelete(target, NativeMethods.CredTypeGeneric, 0))
        {
            return true;
        }
        var err = Marshal.GetLastWin32Error();
        return err == NativeMethods.ErrorNotFound ? false : throw new Win32Exception(err, "CredDelete failed");
    }

    public IReadOnlyList<string> List(string prefix)
    {
        if (!NativeMethods.CredEnumerate(prefix + "*", 0, out var count, out var list))
        {
            var err = Marshal.GetLastWin32Error();
            return err == NativeMethods.ErrorNotFound ? [] : throw new Win32Exception(err, "CredEnumerate failed");
        }
        try
        {
            var names = new List<string>((int)count);
            for (var i = 0; i < count; i++)
            {
                // only the header of each entry is read (type, name); the secret blob is never touched
                var cred = Marshal.PtrToStructure<NativeMethods.Credential>(Marshal.ReadIntPtr(list, i * IntPtr.Size));
                if (cred.Type == NativeMethods.CredTypeGeneric)
                {
                    names.Add(cred.TargetName);
                }
            }
            return names;
        }
        finally
        {
            NativeMethods.CredFree(list);
        }
    }
}

internal static class NativeMethods
{
    internal const uint CredTypeGeneric = 1;
    internal const uint CredPersistLocalMachine = 2;
    internal const int ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredEnumerateW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredEnumerate(string filter, uint flags, out uint count, out IntPtr credentials);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern void CredFree(IntPtr buffer);
}
