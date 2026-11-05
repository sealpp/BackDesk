using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BackDesk.Interop;
using Microsoft.Win32.SafeHandles;

namespace BackDesk.Runtime;

internal static class ChildInputPreparation
{
    internal static int ParentSessionForHelper { get; private set; }

    internal static void ValidateWorker(uint expected, int parent, int current, uint console)
    {
        if (expected == 0 || expected == uint.MaxValue || expected != current || expected == parent
            || parent <= 0 || expected == console)
            throw new InvalidOperationException("Input preparation requires the verified child desktop.");
    }

    internal static async Task<InputMethodPreparation> PrepareAsync(uint child, CancellationToken cancel, bool initializeDesktop = false)
    {
        Native.ValidateChild(child, Native.ChildId(), Paths.ParentSessionId);
        Native.ValidateChildAccount(child);
        string name = "backdesk-input-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(22));
        string? task = null;
        Task<string>? launch = null;
        Process? helper = null;
        bool permitted = false;
        try
        {
            launch = Task.Run(() => TaskLauncher.Run(Paths.Executable,
                ["input-method-prepare", name, child.ToString(CultureInfo.InvariantCulture),
                    Paths.ParentSessionId.ToString(CultureInfo.InvariantCulture), initializeDesktop ? "initialize" : "preserve"], checked((int)child), "input-method"), cancel);
            task = await launch.WaitAsync(deadline.Token);
            await pipe.WaitForConnectionAsync(deadline.Token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)
                || !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Native.ValidateChild(session, child, Paths.ParentSessionId);
            Native.ValidateChild(child, Native.ChildId(), Paths.ParentSessionId);
            helper = Process.GetProcessById(checked((int)pid));
            _ = helper.Handle;
            if (helper.SessionId != child || !string.Equals(helper.MainModule?.FileName, Paths.Executable, StringComparison.OrdinalIgnoreCase))
            {
                helper.Dispose(); helper = null;
                throw new InvalidOperationException("Unexpected input preparation process.");
            }
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            permitted = true;
            await writer.WriteLineAsync("prepare".AsMemory(), deadline.Token);
            string json = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("Input preparation disconnected.");
            var result = JsonSerializer.Deserialize<InputMethodPreparation>(json, Paths.Json)
                ?? throw new IOException("Invalid input preparation result.");
            Log.Info($"input preparation child={child} result={JsonSerializer.Serialize(result, Paths.Json)}");
            return result;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Log.Error("child input preparation", error);
            return new(permitted ? "restoration_unconfirmed" : "kept_original",
                deadline.IsCancellationRequested ? "helper_timeout" : "helper_unavailable");
        }
        finally
        {
            if (helper is not null)
            {
                try
                {
                    if (!helper.HasExited)
                    {
                        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        try { await helper.WaitForExitAsync(exit.Token); }
                        catch (OperationCanceledException) { if (!helper.HasExited) helper.Kill(); }
                    }
                }
                catch (Exception error) { Log.Error("input helper cleanup", error); }
                finally { helper.Dispose(); }
            }
            TaskLauncher.Remove(task);
            if (task is null && launch is not null)
                _ = launch.ContinueWith(completed =>
                {
                    if (completed.IsCompletedSuccessfully) TaskLauncher.Remove(completed.Result);
                    else _ = completed.Exception;
                }, TaskScheduler.Default);
        }
    }

    internal static int Run(string[] args)
    {
        bool read = args[0] == "input-method-read";
        int offset = read ? 1 : 2;
        if (args.Length != offset + (read ? 2 : 3) || !uint.TryParse(args[offset], NumberStyles.None, CultureInfo.InvariantCulture, out uint child)
            || !int.TryParse(args[offset + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int parent))
            throw new ArgumentException("Invalid input preparation arguments.");
        if (!read && args[^1] is not ("initialize" or "preserve")) throw new ArgumentException("Invalid input preparation mode.");
        ValidateWorker(child, parent, Paths.ParentSessionId, Native.ConsoleSessionId());
        ParentSessionForHelper = parent;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var context = new ApplicationContext();
        using var dispatcher = new Control();
        _ = dispatcher.Handle;
        using var start = new System.Windows.Forms.Timer { Interval = 1 };
        int exitCode = 0;
        start.Tick += async (_, _) =>
        {
            start.Stop();
            try
            {
                if (read)
                {
                    using var profiles = new SystemInputProfiles();
                    var first = profiles.Active();
                    bool stable = true;
                    for (int sample = 0; sample < 10; sample++)
                    {
                        await Task.Delay(100);
                        var available = profiles.Enumerate();
                        var current = profiles.Active();
                        if (current != first || !profiles.IsInitialized(current, available)) { stable = false; break; }
                    }
                    using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                    output.WriteLine(JsonSerializer.Serialize(stable ? first : null, Paths.Json));
                }
                else await PrepareInsideChildAsync(args[1], parent, args[^1] == "initialize");
            }
            catch (Exception error) { Log.Error("input preparation helper", error); exitCode = 1; }
            finally { context.ExitThread(); }
        };
        start.Start();
        Application.Run(context);
        return exitCode;
    }

    private static async Task PrepareInsideChildAsync(string name, int parent, bool initializeDesktop)
    {
        if (!name.StartsWith("backdesk-input-", StringComparison.Ordinal) || name.Length != 47)
            throw new ArgumentException("Invalid input preparation endpoint.");
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await pipe.ConnectAsync(connect.Token);
        if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out uint session)
            || !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using var server = Process.GetProcessById(checked((int)pid));
        if (session != parent || server.SessionId != parent
            || !string.Equals(server.MainModule?.FileName, Paths.Executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected input preparation parent.");
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        if (await reader.ReadLineAsync(connect.Token) != "prepare") return;
        InputMethodPreparation? result = null;
        try
        {
            using var profiles = new SystemInputProfiles();
            if (initializeDesktop && !InitializeDesktopInput())
                result = new("kept_original", "desktop_input_unavailable");
            else if (!await WaitForInitializationAsync(profiles))
            {
                var original = profiles.Active();
                result = new("kept_original", "input_not_initialized", original, original);
            }
            else
            {
                using var selection = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                result = await InputMethodPolicy.PrepareAsync(profiles, selection.Token);
            }
        }
        catch (Exception error)
        {
            Log.Error("input preparation discovery", error);
            result ??= new("kept_original", "discovery_failed");
        }
        using var reportDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await writer.WriteLineAsync(JsonSerializer.Serialize(result, Paths.Json).AsMemory(), reportDeadline.Token);
    }

    private static bool InitializeDesktopInput()
    {
        // A fresh hidden RDP desktop can have no foreground window at all. TSF
        // activation then affects auxiliary processes but is lost at first shell
        // focus. Initialize only this new child's shell before selecting a profile.
        if (GetForegroundWindow() != IntPtr.Zero) return true;
        IntPtr shell = GetShellWindow();
        if (shell == IntPtr.Zero || GetWindowThreadProcessId(shell, out uint pid) == 0) return false;
        using var process = Process.GetProcessById(checked((int)pid));
        if (process.SessionId != Paths.ParentSessionId
            || !string.Equals(process.MainModule?.FileName, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), StringComparison.OrdinalIgnoreCase))
            return false;
        bool focused = SetForegroundWindow(shell) && GetForegroundWindow() == shell;
        Log.Info($"input desktop initialization child={Paths.ParentSessionId} shell={pid} focused={focused}");
        return focused;
    }

    private static async Task<bool> WaitForInitializationAsync(SystemInputProfiles profiles)
    {
        var waiting = Stopwatch.StartNew();
        TimeSpan? stableSince = null;
        InputProfileIdentity? previous = null;
        HashSet<InputProfileIdentity> previousEnabled = [];
        while (waiting.Elapsed < TimeSpan.FromSeconds(8))
        {
            var available = profiles.Enumerate();
            var active = profiles.Active();
            var enabled = available.Where(p => p.Enabled).Select(p => p.Identity).ToHashSet();
            bool initialized = profiles.IsInitialized(active, available);
            if (!initialized || active != previous || !enabled.SetEquals(previousEnabled))
            {
                stableSince = initialized ? waiting.Elapsed : null;
                if (active != previous || !enabled.SetEquals(previousEnabled))
                    Log.Info($"input loading child={Paths.ParentSessionId} elapsedMs={waiting.ElapsedMilliseconds} initialized={initialized} active={JsonSerializer.Serialize(active, Paths.Json)} enabled={enabled.Count}");
                previous = active;
                previousEnabled = enabled;
            }
            else if (stableSince is TimeSpan since && waiting.Elapsed - since >= TimeSpan.FromMilliseconds(750)) return true;
            await Task.Delay(100);
        }
        return false;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint id);
}
