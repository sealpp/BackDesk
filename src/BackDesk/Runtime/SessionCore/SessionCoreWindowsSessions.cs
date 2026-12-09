using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BackDesk.Runtime.SessionCore;

internal enum SessionCoreWtsState { Active, Connected, ConnectQuery, Shadow, Disconnected, Idle, Listen, Reset, Down, Init }

internal sealed record SessionCoreWtsSession(uint Id, string Station, SessionCoreWtsState State,
    string ClientName, string UserName, string Domain, ushort Protocol, long LogonFileTime)
{
    internal bool IsOrdinaryRdp(uint consoleId) => Id is > 0 and < 65536 && Id != consoleId && Protocol == 2 &&
        Station.StartsWith("RDP-Tcp#", StringComparison.OrdinalIgnoreCase);
}

internal static class SessionCoreSessionIdentity
{
    internal static bool AccountMatches(SessionCoreInstanceConfiguration instance, SessionCoreWtsSession session)
    {
        var wanted = Aliases(instance.Domain, instance.UserName);
        var actual = Aliases(session.Domain, session.UserName);
        return wanted.Overlaps(actual);
    }

    private static HashSet<string> Aliases(string domain, string user)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { domain + "\\" + user };
        if (domain is "" or "." || string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            result.Add(Environment.MachineName + "\\" + user);
            result.Add(".\\" + user);
            result.Add(user);
        }
        if (user.Contains('@')) result.Add("MicrosoftAccount\\" + user);
        return result;
    }

    internal static void RequireOwned(SessionCoreInstanceConfiguration instance, SessionCoreWtsSession session,
        long startedFileTime, uint consoleId)
    {
        if (!session.IsOrdinaryRdp(consoleId) || !AccountMatches(instance, session) ||
            !string.Equals(session.ClientName, instance.Name, StringComparison.OrdinalIgnoreCase) ||
            session.LogonFileTime <= 0 || session.LogonFileTime < startedFileTime - 20_000_000)
            throw new InvalidOperationException("The RDP session identity does not belong to this SessionCore instance.");
    }
}

internal static class SessionCoreWindowsSessions
{
    internal static uint ConsoleSessionId => WTSGetActiveConsoleSessionId();

    internal static IReadOnlyList<SessionCoreWtsSession> Read()
    {
        if (!WTSEnumerateSessionsW(0, 0, 1, out var buffer, out var count))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var result = new List<SessionCoreWtsSession>();
            var size = Marshal.SizeOf<WtsSessionInfo>();
            for (var index = 0; index < count; index++)
            {
                var info = Marshal.PtrToStructure<WtsSessionInfo>(buffer + index * size);
                var station = Marshal.PtrToStringUni(info.Station) ?? "";
                if (info.Id == 0 || info.Id >= 65536 || info.State == SessionCoreWtsState.Listen)
                {
                    result.Add(new(info.Id, station, info.State, "", "", "", 0, 0));
                    continue;
                }
                try
                {
                    result.Add(new SessionCoreWtsSession(info.Id, station, info.State,
                        QueryString(info.Id, 10), QueryString(info.Id, 5), QueryString(info.Id, 7),
                        QueryProtocol(info.Id), QueryLogonTime(info.Id)));
                }
                catch (Win32Exception error) when (error.NativeErrorCode == 1753)
                {
                    result.Add(new(info.Id, station, info.State, "", "", "", 0, 0));
                }
            }
            return result;
        }
        finally { WTSFreeMemory(buffer); }
    }

    internal static void Logoff(uint sessionId)
    {
        if (!WTSLogoffSession(0, sessionId, false)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static string QueryString(uint session, int kind) => Query(session, kind,
        (pointer, size) => size >= 2 ? (Marshal.PtrToStringUni(pointer, size / 2) ?? "").TrimEnd('\0') : "");

    private static ushort QueryProtocol(uint session) => Query(session, 16,
        (pointer, size) => size >= 2 ? (ushort)Marshal.ReadInt16(pointer) : (ushort)0);

    private static long QueryLogonTime(uint session) => Query(session, 24, (pointer, size) =>
    {
        var offset = Marshal.OffsetOf<WtsInfo>(nameof(WtsInfo.LogonTime)).ToInt32();
        return size >= offset + sizeof(long) ? Marshal.ReadInt64(pointer + offset) : 0;
    });

    private static T Query<T>(uint session, int kind, Func<nint, int, T> convert)
    {
        if (!WTSQuerySessionInformationW(0, session, kind, out var data, out var size))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try { return convert(data, size); }
        finally { WTSFreeMemory(data); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct WtsSessionInfo { public uint Id; public nint Station; public SessionCoreWtsState State; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsInfo
    {
        public SessionCoreWtsState State;
        public uint SessionId, IncomingBytes, OutgoingBytes, IncomingFrames, OutgoingFrames, IncomingCompressedBytes, OutgoingCompressedBytes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Station;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string Domain;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string UserName;
        public long ConnectTime, DisconnectTime, LastInputTime, LogonTime, CurrentTime;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSEnumerateSessionsW(nint server, uint reserved, uint version, out nint buffer, out int count);
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQuerySessionInformationW(nint server, uint session, int kind, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSLogoffSession(nint server, uint session, bool wait);
}
