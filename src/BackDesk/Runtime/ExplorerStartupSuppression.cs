using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BackDesk.Runtime;

// Explorer's per-session flags are undocumented. Failure must leave login usable,
// without changing Run entries, logon scripts, tasks, or machine configuration.
internal sealed class ExplorerStartupSuppression : IDisposable
{
    internal const string SessionInfoPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo";
    private static readonly string[] MarkerNames = ["StartupHasBeenRun", "RunStuffHasBeenRun"];
    private readonly int _parent;
    private readonly Func<uint?> _child;
    private readonly Func<uint> _console;
    private readonly Func<uint, bool> _sameAccount;
    private readonly Func<RegistryKey?> _openSessionInfo;
    private readonly List<(RegistryKey Key, bool Created)> _keys = [];
    private System.Windows.Forms.Timer? _timer;
    private bool _finished, _disposed;
    private int? _lastProbeError;

    internal uint? SessionId { get; private set; }
    internal int CreatedMarkerCount { get; private set; }
    internal bool Finished => _finished;

    internal ExplorerStartupSuppression(int parent, Func<uint?> child, Func<uint> console,
        Func<uint, bool> sameAccount, Func<RegistryKey?> openSessionInfo)
    {
        _parent = parent;
        _child = child;
        _console = console;
        _sameAccount = sameAccount;
        _openSessionInfo = openSessionInfo;
    }

    internal static ExplorerStartupSuppression? Begin(uint? existingChild)
    {
        // Reconnecting an existing desktop must not change its startup state.
        if (existingChild is not null) return null;
        var scope = new ExplorerStartupSuppression(Paths.ParentSessionId, Native.ChildId,
            Native.ConsoleSessionId, Native.SessionAccountMatchesCurrent,
            () => Registry.CurrentUser.OpenSubKey(SessionInfoPath, writable: true));
        scope._timer = new System.Windows.Forms.Timer { Interval = 25 };
        scope._timer.Tick += (_, _) => scope.Observe();
        scope._timer.Start();
        return scope;
    }

    internal void Observe()
    {
        if (_finished || _disposed) return;
        bool registryStarted = false;
        try
        {
            // ChildId excludes reserved IDs that do not yet have a real session.
            if (_child() is not uint child) return;
            Native.ValidateChild(child, _child(), _parent);
            if (child == _console()) throw new InvalidOperationException("Refusing to modify the console session.");
            if (SessionId is uint previous && previous != child)
                throw new InvalidOperationException("The child changed during startup suppression.");
            SessionId = child;
            if (!_sameAccount(child)) { Finish("account_mismatch"); return; }
            using var sessionInfo = _openSessionInfo();
            if (sessionInfo is null) { Finish("unavailable"); return; }
            Native.ValidateChild(child, _child(), _parent);
            if (child == _console()) throw new InvalidOperationException("The child became the console session.");
            registryStarted = true;
            RegistryKey session = OpenVolatile(sessionInfo, child.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // Either flag means Explorer may already be processing startup. Do not
            // rewrite its state or claim that a late attempt skipped startup apps.
            foreach (string name in MarkerNames)
            {
                using var existing = session.OpenSubKey(name);
                if (existing is not null) { Finish("already_processed"); return; }
            }
            foreach (string name in MarkerNames)
            {
                OpenVolatile(session, name);
                if (_keys[^1].Created) CreatedMarkerCount++;
            }
            Finish("prepared");
        }
        catch (DesktopException error) when (error.Code == "account_verification_failed")
        {
            // The session exists before its account name is always queryable.
        }
        catch (Win32Exception error) when (!registryStarted)
        {
            // WTS queries can be denied while a new session is being allocated.
            // Keep observing within the login deadline; never treat this as a
            // verified session or relax ChildId's strict behavior elsewhere.
            if (_lastProbeError != error.NativeErrorCode)
            {
                Log.Info($"startup suppression awaiting_session nativeError={error.NativeErrorCode}");
                _lastProbeError = error.NativeErrorCode;
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException
            or System.Security.SecurityException or System.Security.Principal.IdentityNotMappedException or InvalidOperationException)
        {
            ReleaseKeys();
            if (error is Win32Exception native)
                Log.Warn($"startup suppression registry_error nativeError={native.NativeErrorCode}");
            Log.Error("startup suppression unavailable", error);
            Finish("unavailable");
        }
    }

    private RegistryKey OpenVolatile(RegistryKey parent, string name)
    {
        const int volatileOption = 1, readWriteAndDelete = 0x3001f;
        int error = RegCreateKeyExW(parent.Handle, name, 0, null, volatileOption,
            readWriteAndDelete, IntPtr.Zero, out var handle, out int disposition);
        if (error != 0) { handle.Dispose(); throw new Win32Exception(error); }
        var key = RegistryKey.FromHandle(handle);
        _keys.Add((key, disposition == 1));
        return key;
    }

    private void Finish(string outcome)
    {
        StopWatching();
        Log.Info($"startup suppression {outcome} child={SessionId} createdMarkers={CreatedMarkerCount}");
    }

    internal void StopWatching()
    {
        _finished = true;
        _timer?.Dispose();
        _timer = null;
    }

    private void ReleaseKeys()
    {
        // Delete only empty keys we actually created, via their original handles.
        // A removed/replaced SessionInfo path must never redirect cleanup elsewhere.
        foreach (var (key, created) in Enumerable.Reverse(_keys))
        {
            try
            {
                if (created && key.SubKeyCount == 0 && key.ValueCount == 0)
                {
                    int error = RegDeleteKeyExW(key.Handle, "", 0, 0);
                    if (error is not (0 or 2 or 1018)) throw new Win32Exception(error);
                }
            }
            catch (IOException) { /* Windows may already have deleted the original key. */ }
            catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or System.Security.SecurityException)
            { Log.Error("startup suppression cleanup", error); }
            finally { key.Dispose(); }
        }
        _keys.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatching();
        ReleaseKeys();
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegCreateKeyExW(SafeRegistryHandle key, string subKey, int reserved,
        string? keyClass, int options, int access, IntPtr securityAttributes,
        out SafeRegistryHandle result, out int disposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteKeyExW(SafeRegistryHandle key, string subKey, int access, int reserved);
}
