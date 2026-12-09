using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BackDesk.Runtime.SessionCore;

internal sealed class SessionCoreOwnedProcess : IDisposable
{
    private readonly Process process;
    private readonly object outputGate = new();
    private string stdoutTail = "";
    private string stderrTail = "";
    internal SessionCoreOwnedProcess(Process process) => this.process = process;
    internal int Id => process.Id;
    internal bool HasExited => process.HasExited;
    internal int? ExitCode => HasExited ? process.ExitCode : null;
    internal StreamWriter? Input { get; init; }
    internal string StdoutTail { get { lock (outputGate) return stdoutTail; } }
    internal string StderrTail { get { lock (outputGate) return stderrTail; } }
    internal void AppendStdout(string line) => Append(ref stdoutTail, line);
    internal void AppendStderr(string line) => Append(ref stderrTail, line);
    private void Append(ref string target, string line)
    {
        lock (outputGate)
        {
            target = (target + line + '\n').Length <= 8192 ? target + line + '\n' : (target + line + '\n')[^8192..];
        }
    }
    internal void KillTree()
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    }
    internal async Task WaitForExitAsync(TimeSpan timeout)
    {
        try { await process.WaitForExitAsync().WaitAsync(timeout).ConfigureAwait(false); } catch (TimeoutException) { }
    }
    public void Dispose() => process.Dispose();
}

internal static class SessionCoreProcessLauncher
{
    internal static SessionCoreOwnedProcess StartRdpClient(string executable, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var process = Process.Start(start) ?? throw new IOException("Could not start the SessionCore RDP client.");
        var owned = new SessionCoreOwnedProcess(process) { Input = process.StandardInput };
        _ = Task.Run(() => DrainStandardOutputAsync(process, owned));
        _ = Task.Run(() => DrainStandardErrorAsync(process, owned));
        return owned;
    }

    internal static SessionCoreOwnedProcess StartInSession(string executable, IReadOnlyList<string> arguments,
        string workingDirectory, uint sessionId)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new FileNotFoundException("Target-session executable is missing.", executable);
        if (!WTSQueryUserToken(sessionId, out var userToken)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not query the target session user token.");
        try
        {
            if (!DuplicateTokenEx(userToken, 0x2000000 | 0x0001 | 0x0002 | 0x0008, 0, 2, 1, out var primary))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not duplicate the target session token.");
            try
            {
                var commandLine = Quote(executable) + string.Concat(arguments.Select(value => " " + Quote(value)));
                var mutable = new StringBuilder(commandLine);
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = "winsta0\\default" };
                var environment = nint.Zero;
                var flags = 0x00000400u;
                ProcessInformation information;
                try
                {
                    if (CreateEnvironmentBlock(out environment, primary, false)) flags |= 0x00000200;
                    if (!CreateProcessAsUserW(primary, null, mutable, 0, 0, false, flags, environment,
                        workingDirectory, ref startup, out information))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the target-session process.");
                }
                finally { if (environment != 0) DestroyEnvironmentBlock(environment); }
                try
                {
                    var process = Process.GetProcessById(checked((int)information.ProcessId));
                    if ((uint)process.SessionId != sessionId)
                    {
                        process.Kill(entireProcessTree: true);
                        throw new InvalidOperationException("The target-session process started in the wrong Windows session.");
                    }
                    return new SessionCoreOwnedProcess(process);
                }
                finally
                {
                    CloseHandle(information.Process);
                    CloseHandle(information.Thread);
                }
            }
            finally { CloseHandle(primary); }
        }
        finally { CloseHandle(userToken); }
    }

    private static async Task DrainStandardOutputAsync(Process process, SessionCoreOwnedProcess owned)
    {
        try { while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line) owned.AppendStdout(line); }
        catch { }
    }

    private static async Task DrainStandardErrorAsync(Process process, SessionCoreOwnedProcess owned)
    {
        try { while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line) owned.AppendStderr(line); }
        catch { }
    }

    private static string Quote(string value)
    {
        if (value.Length != 0 && !value.Any(char.IsWhiteSpace) && !value.Contains('"')) return value;
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size; public string? Reserved; public string? Desktop; public string? Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2; public nint Reserved2Pointer, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint sessionId, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(nint existing, uint access, nint attributes, uint impersonationLevel, uint tokenType, out nint duplicate);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessAsUserW(nint token, string? application,
        StringBuilder commandLine, nint processAttributes, nint threadAttributes, bool inheritHandles, uint flags, nint environment,
        string? currentDirectory, ref StartupInfo startup, out ProcessInformation information);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out nint environment, nint token, bool inherit);
    [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(nint environment);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
