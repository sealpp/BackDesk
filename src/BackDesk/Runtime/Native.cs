using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace BackDesk.Runtime;

internal static class Native
{
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSGetChildSessionId(out uint id);
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSIsChildSessionsEnabled(out bool enabled);
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSEnableChildSessions(bool enabled);
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSLogoffSession(IntPtr server, uint session, bool wait);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int kind, out IntPtr buffer, out uint bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr buffer);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, out TokenStatistics value, int length, out int returned);

    [StructLayout(LayoutKind.Sequential)] private struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] private struct TokenStatistics
    {
        public Luid TokenId, AuthenticationId;
        public long ExpirationTime;
        public int TokenType, ImpersonationLevel;
        public uint DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount;
        public Luid ModifiedId;
    }

    private static string? _logonId;
    internal static string LogonId()
    {
        if (_logonId is not null) return _logonId;
        using var identity = WindowsIdentity.GetCurrent();
        if (!GetTokenInformation(identity.AccessToken, 10, out var info, Marshal.SizeOf<TokenStatistics>(), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return _logonId = $"{info.AuthenticationId.High:X8}{info.AuthenticationId.Low:X8}";
    }

    internal static uint? ChildId()
    {
        if (!WTSGetChildSessionId(out uint id))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 1168) return null;
            throw new Win32Exception(error);
        }
        return ResolveChildId(id, session =>
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, session, 8, out var buffer, out _))
                return (false, Marshal.GetLastWin32Error());
            WTSFreeMemory(buffer);
            return (true, 0);
        });
    }

    internal static uint? ResolveChildId(uint id, Func<uint, (bool Exists, int Error)> query)
    {
        if (id == uint.MaxValue) return null;
        var result = query(id);
        if (result.Exists) return id;
        // A child-mode RDP connection can reserve an ID before Windows creates
        // a session. Keep access-denied and other failures distinct from absence.
        if (result.Error is 2 or 7022) return null;
        throw new Win32Exception(result.Error);
    }

    internal static bool ChildSessionsEnabled()
    {
        if (!WTSIsChildSessionsEnabled(out bool enabled)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return enabled;
    }

    internal static bool EnableChildSessions()
    {
        if (ChildSessionsEnabled()) return false;
        if (!WTSEnableChildSessions(true)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return true;
    }

    internal static bool SessionExists(uint session)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, 8, out var buffer, out _)) return false;
        WTSFreeMemory(buffer);
        return true;
    }

    internal static uint ConsoleSessionId() => WTSGetActiveConsoleSessionId();

    internal static bool SessionActive(uint session)
    {
        return SessionState(session) == 0;
    }

    internal static int? SessionState(uint session)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, 8, out var buffer, out _)) return null;
        try { return Marshal.ReadInt32(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    internal static void ValidateChild(uint target, uint? expected, int parent)
    {
        if (target == 0 || target == uint.MaxValue || target == parent || target != expected)
            throw new InvalidOperationException("The target is not this parent session's child.");
    }

    internal static void LogoffOwnedChild(uint target)
    {
        ValidateChild(target, ChildId(), Paths.ParentSessionId);
        if (!WTSLogoffSession(IntPtr.Zero, target, false)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static void ValidateChildAccount(uint child)
    {
        ValidateChild(child, ChildId(), Paths.ParentSessionId);
        if (!SessionAccountMatchesCurrent(child)) throw new DesktopException("account_mismatch", "子桌面的登录账户与当前 Windows 账户不一致。");
    }

    internal static bool SessionAccountMatchesCurrent(uint session)
    {
        string Read(int kind)
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, session, kind, out var data, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try { return Marshal.PtrToStringUni(data) ?? ""; }
            finally { WTSFreeMemory(data); }
        }
        string user = Read(5), domain = Read(7);
        if (string.IsNullOrWhiteSpace(user)) throw new DesktopException("account_verification_failed", "无法确认子桌面的登录账户。");
        var account = string.IsNullOrEmpty(domain) ? new NTAccount(user) : new NTAccount(domain, user);
        var actual = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
        using var current = WindowsIdentity.GetCurrent();
        return actual == current.User;
    }

    internal static async Task<int?> ProbeWorkerAsync(uint expectedChild, string executable, CancellationToken cancel)
    {
        ValidateChild(expectedChild, ChildId(), Paths.ParentSessionId);
        using var pipe = new NamedPipeClientStream(".", Paths.WorkerPipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(250, cancel); }
        catch (TimeoutException) { return null; }
        catch (IOException) { return null; }
        if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out uint actual)
            || !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid)) throw new Win32Exception(Marshal.GetLastWin32Error());
        ValidateChild(actual, expectedChild, Paths.ParentSessionId);
        using var process = Process.GetProcessById(checked((int)pid));
        if (process.SessionId != expectedChild || !string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The worker endpoint does not match the deployed Cua executable.");
        return process.Id;
    }

    internal static void StopVerifiedWorker(int? pid, uint child, string executable)
    {
        if (pid is null) return;
        ValidateChild(child, ChildId(), Paths.ParentSessionId);
        Process process;
        try { process = Process.GetProcessById(pid.Value); }
        catch (ArgumentException) { return; }
        using (process)
        {
            _ = process.Handle;
            if (process.HasExited) return;
            if (process.SessionId != child || !string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing to stop a process outside the owned child session.");
            process.Kill();
            if (!process.WaitForExit(5000)) throw new TimeoutException("The worker has not stopped.");
        }
    }
}
