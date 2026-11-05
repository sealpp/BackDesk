using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;

namespace BackDesk.Runtime;

internal sealed class LoginAccount(string domain, string userName)
{
    internal string Domain { get; } = domain;
    internal string UserName { get; } = userName;
    internal string QualifiedName => string.IsNullOrEmpty(Domain) ? UserName : Domain + "\\" + UserName;

    [StructLayout(LayoutKind.Sequential)]
    private struct UserInfo24
    {
        public int InternetIdentity;
        public uint Flags;
        public nint Provider, Principal, Sid;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? server, string user, int level, out nint data);
    [DllImport("netapi32.dll")] private static extern int NetApiBufferFree(nint data);

    internal static LoginAccount Current()
    {
        int status = NetUserGetInfo(null, Environment.UserName, 24, out var data);
        if (status == 0)
        {
            try
            {
                var info = Marshal.PtrToStructure<UserInfo24>(data);
                if (info.InternetIdentity != 0 && string.Equals(Marshal.PtrToStringUni(info.Provider), "MicrosoftAccount", StringComparison.OrdinalIgnoreCase))
                {
                    string? principal = Marshal.PtrToStringUni(info.Principal);
                    if (!string.IsNullOrWhiteSpace(principal)) return new("MicrosoftAccount", principal);
                }
            }
            finally { NetApiBufferFree(data); }
        }

        using var identity = WindowsIdentity.GetCurrent();
        string[] name = identity.Name.Split('\\', 2);
        return name.Length == 2 ? new(name[0], name[1]) : new("", name[0]);
    }

    public override string ToString() => "Windows account";
}

// Never put credentials in DesktopState, control-pipe messages, or log records.
internal sealed class LoginCredentials(LoginAccount account, SecureString password, bool remember = false) : IDisposable
{
    private SecureString? _password = password;
    internal LoginAccount Account { get; } = account;
    internal bool Remember { get; } = remember;
    internal int Length => (_password ?? throw new ObjectDisposedException(nameof(LoginCredentials))).Length;

    internal static LoginCredentials FromText(LoginAccount account, string password, bool remember = false)
    {
        if (password.Length == 0 || password.IndexOf('\0') >= 0) throw new ArgumentException("请输入账户密码。");
        var secret = new SecureString();
        foreach (char character in password) secret.AppendChar(character);
        secret.MakeReadOnly();
        return new(account, secret, remember);
    }

    internal void UseBstr(Action<nint> use)
    {
        nint buffer = Marshal.SecureStringToBSTR(_password ?? throw new ObjectDisposedException(nameof(LoginCredentials)));
        try { use(buffer); }
        finally { Marshal.ZeroFreeBSTR(buffer); }
    }

    internal void UseUnicode(Action<nint, int> use)
    {
        var secret = _password ?? throw new ObjectDisposedException(nameof(LoginCredentials));
        nint buffer = Marshal.SecureStringToGlobalAllocUnicode(secret);
        try { use(buffer, checked(secret.Length * sizeof(char))); }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(buffer); }
    }

    public void Dispose() => Interlocked.Exchange(ref _password, null)?.Dispose();
    public override string ToString() => "[credentials]";
}
