using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Toolbox.Core;

/// <summary>
/// Anthropic API key in Windows Credential Manager (generic credential "EdgeToolbox:AnthropicApiKey",
/// persisted LOCAL_MACHINE = this user on this PC). The key never touches settings or logs.
/// KeySource ("company" | "personal") is <see cref="AppSettings.KeySource"/> in settings.json. Older builds kept it
/// as an untyped extra under the same JSON name, so existing values load unchanged.
/// </summary>
public sealed class CredentialKeyStore : IKeyStore
{
    public const string DefaultTarget = "EdgeToolbox:AnthropicApiKey";
    private readonly ISettingsStore _settings;

    public CredentialKeyStore(ISettingsStore settings, string targetName = DefaultTarget)
    {
        _settings = settings;
        TargetName = targetName;
    }

    public string TargetName { get; }

    public string KeySource
    {
        get => string.Equals(_settings.Load().KeySource?.Trim(), "personal", StringComparison.OrdinalIgnoreCase) ? "personal" : "company";
        set
        {
            var v = value?.Trim().ToLowerInvariant();
            if (v is not ("company" or "personal"))
                throw new ArgumentException("KeySource must be \"company\" or \"personal\".", nameof(value));
            var s = _settings.Load();
            s.KeySource = v;
            _settings.Save(s);
        }
    }

    public string? GetApiKey()
    {
        if (!Native.CredReadW(TargetName, Native.CRED_TYPE_GENERIC, 0, out var ptr))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == Native.ERROR_NOT_FOUND) return null;
            throw new Win32Exception(err, "Couldn't read the API key from Windows Credential Manager.");
        }
        try
        {
            var cred = Marshal.PtrToStructure<Native.CREDENTIAL>(ptr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            var key = Encoding.Unicode.GetString(bytes);
            return string.IsNullOrWhiteSpace(key) ? null : key;
        }
        finally { Native.CredFree(ptr); }
    }

    public void SetApiKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("The API key is empty.", nameof(key));
        var bytes = Encoding.Unicode.GetBytes(key.Trim());
        if (bytes.Length > 5 * 512) throw new ArgumentException("The API key is too long.", nameof(key));
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var cred = new Native.CREDENTIAL
            {
                Type = Native.CRED_TYPE_GENERIC,
                TargetName = TargetName,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = Native.CRED_PERSIST_LOCAL_MACHINE,
                UserName = Environment.UserName,
                Comment = "Edge Toolbox - Anthropic API key",
            };
            if (!Native.CredWriteW(ref cred, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Couldn't save the API key to Windows Credential Manager.");
        }
        finally
        {
            // Wipe the unmanaged copy of the key.
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
            Array.Clear(bytes);
        }
    }

    public void ClearApiKey()
    {
        if (!Native.CredDeleteW(TargetName, Native.CRED_TYPE_GENERIC, 0))
        {
            var err = Marshal.GetLastWin32Error();
            if (err != Native.ERROR_NOT_FOUND)
                throw new Win32Exception(err, "Couldn't remove the API key from Windows Credential Manager.");
        }
    }

    /// <summary>"sk-ant-...abcd" style hint for display. Never shows the key.</summary>
    public static string Mask(string? key) =>
        string.IsNullOrEmpty(key) ? "(none)" : key.Length <= 12 ? "****" : $"{key[..7]}...{key[^4..]}";

    private static class Native
    {
        public const uint CRED_TYPE_GENERIC = 1;
        public const uint CRED_PERSIST_LOCAL_MACHINE = 2;
        public const int ERROR_NOT_FOUND = 1168;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct CREDENTIAL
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

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredWriteW(ref CREDENTIAL credential, uint flags);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredDeleteW(string target, uint type, uint flags);

        [DllImport("advapi32.dll")]
        public static extern void CredFree(IntPtr buffer);
    }
}
