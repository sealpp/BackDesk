using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace BackDesk.Runtime.SessionCore;

internal static class SessionCoreTokens
{
    internal static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    internal static string Sha256Hex(string token)
    {
        if (!IsHexToken(token)) throw new ArgumentException("SessionCore control tokens must be 64 lowercase hex characters.");
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token))).ToLowerInvariant();
    }

    internal static bool IsHexToken(string token) =>
        token.Length == 64 && token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void WriteUserTokenFile(string path, string ownerSid, string token)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("The SessionCore token path must be absolute.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, token + Environment.NewLine, new UTF8Encoding(false));
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var (sid, rights) in new[]
            {
                (new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl),
                (new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl),
                (new SecurityIdentifier(ownerSid), FileSystemRights.Read)
            })
                security.AddAccessRule(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
            new FileInfo(temporary).SetAccessControl(security);
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static string? ReadUserTokenFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var token = File.ReadAllText(path).Trim();
            return IsHexToken(token) ? token : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
