using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;

namespace BackDesk.Runtime;

internal static class CredentialStore
{
    private const uint Generic = 1, LocalMachine = 2;
    internal const int MaximumPasswordLength = 1280;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist, AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out nint credential);
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(nint credential);

    // Credential Manager scopes this entry to the current Windows user. LocalMachine
    // persistence survives sign-out on this device; runtime Session/LUID values do not.
    internal static string Target(string channel) => "BackDesk/child-session/" + channel;

    private static nint ReadEntry(string channel)
    {
        if (CredRead(Target(channel), Generic, 0, out var entry)) return entry;
        int error = Marshal.GetLastWin32Error();
        if (error == 1168) return 0;
        throw new Win32Exception(error);
    }

    private static unsafe void ReleaseEntry(nint entry)
    {
        try
        {
            var value = Marshal.PtrToStructure<Credential>(entry);
            if (value.Blob != 0 && value.BlobSize <= MaximumPasswordLength * sizeof(char))
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)value.Blob, checked((int)value.BlobSize)));
        }
        finally { CredFree(entry); }
    }

    internal static bool Contains(string channel)
    {
        nint entry = ReadEntry(channel);
        if (entry == 0) return false;
        ReleaseEntry(entry);
        return true;
    }

    internal static LoginCredentials? Read(LoginAccount account, string channel)
    {
        nint entry = ReadEntry(channel);
        if (entry == 0) return null;
        try
        {
            var value = Marshal.PtrToStructure<Credential>(entry);
            if (!string.Equals(value.UserName, account.QualifiedName, StringComparison.OrdinalIgnoreCase)
                || value.Type != Generic || value.Blob == 0 || value.BlobSize == 0
                || value.BlobSize % sizeof(char) != 0 || value.BlobSize > MaximumPasswordLength * sizeof(char))
                throw new DesktopException("saved_credentials_unavailable", "已保存的登录信息不可用，请重新输入账户密码。");
            var password = new SecureString();
            try
            {
                for (int offset = 0; offset < value.BlobSize; offset += sizeof(char))
                {
                    char character = unchecked((char)Marshal.ReadInt16(value.Blob, offset));
                    if (character == '\0') throw new DesktopException("saved_credentials_unavailable", "已保存的登录信息不可用，请重新输入账户密码。");
                    password.AppendChar(character);
                }
                password.MakeReadOnly();
                return new(account, password);
            }
            catch { password.Dispose(); throw; }
        }
        finally { ReleaseEntry(entry); }
    }

    internal static void Save(LoginCredentials credentials, string channel)
    {
        if (credentials.Length == 0 || credentials.Length > MaximumPasswordLength) throw new ArgumentException("账户密码长度不受支持。");
        credentials.UseUnicode((buffer, bytes) =>
        {
            var value = new Credential
            {
                Type = Generic, TargetName = Target(channel), UserName = credentials.Account.QualifiedName,
                BlobSize = checked((uint)bytes), Blob = buffer, Persist = LocalMachine
            };
            if (!CredWrite(ref value, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        });
    }

    internal static void Forget(string channel)
    {
        if (CredDelete(Target(channel), Generic, 0)) return;
        int error = Marshal.GetLastWin32Error();
        if (error != 1168) throw new Win32Exception(error);
    }
}
