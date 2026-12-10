using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace BackDesk.Runtime.SessionCore;

internal sealed record SessionCoreManagedAccount(string Name, string Sid, string ProfilePath);

internal static class SessionCoreAccounts
{
    internal static readonly string[] Names = ["BdCoreA", "BdCoreB", "BdCoreC", "BdCoreD"];

    internal static IReadOnlyList<(SessionCoreManagedAccount Account, string Password)> ProvisionAll()
    {
        var created = new List<(SessionCoreManagedAccount Account, string Password)>();
        try
        {
            foreach (var name in Names)
            {
                if (AccountExists(name)) throw new InvalidOperationException("The SessionCore managed account already exists: " + name);
                var password = NewPassword();
                CreateAccount(name, password);
                var sid = new NTAccount(name).Translate(typeof(SecurityIdentifier)).Value;
                AddToRemoteDesktopUsers(name);
                created.Add((new SessionCoreManagedAccount(name, sid, Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") + "\\", "Users", name)), password));
            }
            return created;
        }
        catch
        {
            foreach (var (account, _) in created.AsEnumerable().Reverse()) DeleteAccountBestEffort(account);
            throw;
        }
    }

    internal static IReadOnlyList<(SessionCoreManagedAccount Account, string Password)> EnsureAll(string stateDirectory)
    {
        // Idempotent provisioning: reuse accounts that already have a stored credential,
        // recreate broken ones (present without a credential), create missing ones. Used by
        // both install and repair so pool growth applies on upgrade without uninstalling.
        var provisioned = new List<(SessionCoreManagedAccount Account, string Password)>();
        var created = new List<SessionCoreManagedAccount>();
        try
        {
            foreach (var name in Names)
            {
                var profilePath = Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") + "\\", "Users", name);
                if (AccountExists(name))
                {
                    var account = new SessionCoreManagedAccount(name, SidFor(name), profilePath);
                    if (File.Exists(SessionCoreCredentialStore.FileFor(stateDirectory, name)))
                    {
                        provisioned.Add((account, SessionCoreCredentialStore.Read(stateDirectory, name)));
                        continue;
                    }
                    DeleteAccount(account);
                }
                var password = NewPassword();
                CreateAccount(name, password);
                var createdAccount = new SessionCoreManagedAccount(name, SidFor(name), profilePath);
                created.Add(createdAccount);
                AddToRemoteDesktopUsers(name);
                SessionCoreCredentialStore.Save(stateDirectory, name, password);
                provisioned.Add((createdAccount, password));
            }
            return provisioned;
        }
        catch
        {
            foreach (var account in created.AsEnumerable().Reverse()) DeleteAccountBestEffort(account);
            throw;
        }
    }

    internal static void DeleteAll(IEnumerable<SessionCoreManagedAccount> accounts)
    {
        var errors = new List<string>();
        foreach (var account in accounts)
        {
            try { DeleteAccount(account); }
            catch (Exception error) { errors.Add(account.Name + ": " + error.Message); }
        }
        if (errors.Count != 0) throw new InvalidOperationException("SessionCore account cleanup failed: " + string.Join("; ", errors));
    }

    internal static void DeleteAccountBestEffort(SessionCoreManagedAccount account)
    {
        try { DeleteAccount(account); } catch { }
    }

    private static string SidFor(string name) => new NTAccount(name).Translate(typeof(SecurityIdentifier)).Value;

    private static bool AccountExists(string name)
    {
        var result = NetUserGetInfo(null, name, 0, out var data);
        if (data != 0) NetApiBufferFree(data);
        return result == 0;
    }

    private static void CreateAccount(string name, string password)
    {
        var info = new UserInfo1
        {
            Name = name,
            Password = password,
            Privilege = 1,
            Comment = "BackDesk SessionCore isolated desktop account",
            Flags = 0x0001 | 0x0200 | 0x10000
        };
        var result = NetUserAdd(null, 1, ref info, out var parameter);
        if (result != 0) throw new Win32Exception(result, "Could not create the SessionCore account " + name + " (parameter " + parameter + ")");
    }

    private static void AddToRemoteDesktopUsers(string name)
    {
        var group = new SecurityIdentifier("S-1-5-32-555").Translate(typeof(NTAccount)).Value.Split('\\')[^1];
        var member = new LocalGroupMemberInfo3 { DomainAndName = Environment.MachineName + "\\" + name };
        var result = NetLocalGroupAddMembers(null, group, 3, ref member, 1);
        if (result is 0 or 1378) return;
        throw new Win32Exception(result, "Could not add " + name + " to the Remote Desktop Users group");
    }

    private static void DeleteAccount(SessionCoreManagedAccount account)
    {
        var result = NetUserDel(null, account.Name);
        if (result is not (0 or 2221)) throw new Win32Exception(result, "Could not delete the SessionCore account " + account.Name);
        DeleteProfileIfOwned(account);
    }

    private static void DeleteProfileIfOwned(SessionCoreManagedAccount account)
    {
        var profileRoot = Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") + "\\", "Users");
        var expected = Path.GetFullPath(Path.Combine(profileRoot, account.Name)).TrimEnd('\\');
        var actual = Path.GetFullPath(account.ProfilePath).TrimEnd('\\');
        if (!expected.Equals(actual, StringComparison.OrdinalIgnoreCase)) return;
        if (!Directory.Exists(actual)) return;
        if (!DeleteProfile(account.Sid, null, null))
        {
            var error = Marshal.GetLastWin32Error();
            if (!Directory.Exists(actual)) return;
            throw new Win32Exception(error, "Could not delete the SessionCore profile " + actual);
        }
    }

    private static string NewPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789!#$%";
        var bytes = RandomNumberGenerator.GetBytes(32);
        var chars = new char[32];
        for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[bytes[i] % alphabet.Length];
        chars[0] = 'B'; chars[1] = 'd'; chars[2] = '9'; chars[3] = '!';
        return new string(chars);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Password;
        public uint PasswordAge;
        public uint Privilege;
        [MarshalAs(UnmanagedType.LPWStr)] public string? HomeDirectory;
        [MarshalAs(UnmanagedType.LPWStr)] public string Comment;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ScriptPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LocalGroupMemberInfo3 { [MarshalAs(UnmanagedType.LPWStr)] public string DomainAndName; }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] private static extern int NetUserAdd(string? server, uint level, ref UserInfo1 info, out uint parameterError);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] private static extern int NetUserDel(string? server, string userName);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] private static extern int NetUserGetInfo(string? server, string userName, uint level, out nint data);
    [DllImport("netapi32.dll")] private static extern int NetApiBufferFree(nint buffer);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] private static extern int NetLocalGroupAddMembers(string? server, string group, uint level, ref LocalGroupMemberInfo3 member, uint count);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool DeleteProfile(string sid, string? profilePath, string? computerName);
}

internal static class SessionCoreCredentialStore
{
    internal static string FileFor(string stateDirectory, string instance) => Path.Combine(stateDirectory, "credentials", instance + ".dpapi");

    internal static void Save(string stateDirectory, string instance, string password)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        var entropy = Entropy(instance);
        var protectedBytes = ProtectedData.Protect(bytes, entropy, DataProtectionScope.LocalMachine);
        var path = FileFor(stateDirectory, instance);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, protectedBytes);
        CryptographicOperations.ZeroMemory(bytes);
    }

    internal static string Read(string stateDirectory, string instance)
    {
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(FileFor(stateDirectory, instance)), Entropy(instance), DataProtectionScope.LocalMachine);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Entropy(string instance) => SHA256.HashData(Encoding.UTF8.GetBytes("BackDesk.SessionCore credential\0" + Environment.MachineName + "\0" + instance));
}
