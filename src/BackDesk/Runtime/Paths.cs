using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackDesk.Runtime;

internal static class Paths
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    internal static readonly int ParentSessionId = Process.GetCurrentProcess().SessionId;
    internal static string Channel { get; private set; } = "main";
    internal static string Identity => $"{WindowsIdentity.GetCurrent().User!.Value}-{ParentSessionId}-{Native.LogonId()}-{Channel}";
    internal static string StateDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackDesk", Identity);
    internal static string ControlPipe => "backdesk-control-" + Identity;
    internal static string WorkerPipe => "backdesk-cua-" + Identity;
    internal static string WorkerSocket => @"\\.\pipe\" + WorkerPipe;
    internal static string HostMutex => @"Local\BackDesk-host-" + Identity;
    internal static string BootstrapMutex => @"Local\BackDesk-bootstrap-" + Identity;
    internal static string Executable => Path.Combine(AppContext.BaseDirectory, "BackDesk.exe");
    internal static string StateFile => Path.Combine(StateDirectory, "state.json");
    internal static string MainStateFile => Path.Combine(StateDirectoryForChannel("main"), "state.json");
    internal static string EnvironmentFile => Path.Combine(StateDirectory, "environment.json");
    internal static string FailureFile => Path.Combine(StateDirectory, "last-startup-failure.json");

    internal static void SetChannel(string channel)
    {
        ValidateChannel(channel);
        Channel = channel;
    }

    internal static string StateDirectoryForChannel(string channel)
    {
        ValidateChannel(channel);
        var identity = $"{WindowsIdentity.GetCurrent().User!.Value}-{ParentSessionId}-{Native.LogonId()}-{channel}";
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackDesk", identity);
    }

    private static void ValidateChannel(string channel)
    {
        if (!Regex.IsMatch(channel, "^[a-z0-9][a-z0-9-]{0,40}$")) throw new ArgumentException("Invalid channel name.");
    }

    internal static T? Read<T>(string path)
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (IOException) { return default; }
        catch (JsonException) { return default; }
    }

    internal static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
        File.Move(temporary, path, true);
    }
}

internal static class Log
{
    internal static string FilePath => Path.Combine(Paths.StateDirectory, $"backdesk-{Environment.ProcessId}.log");
    internal static string? LastWriteError { get; private set; }
    internal static void Info(string message) => Write("info", message);
    internal static void Warn(string message) => Write("warn", message);
    internal static void Error(string message, Exception? error = null) =>
        Write("error", error is null ? message : $"{message}: {error.GetType().Name}{(error is DesktopException known ? " (" + known.Code + ")" : "")} 0x{error.HResult:X8}");

    private static readonly object Gate = new();
    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Paths.StateDirectory);
                string file = FilePath;
                if (File.Exists(file) && new FileInfo(file).Length > 1024 * 1024) File.Move(file, file + ".previous", true);
                File.AppendAllText(file, $"{DateTimeOffset.Now:O} {level} {message}{Environment.NewLine}");
                LastWriteError = null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { LastWriteError = $"{error.GetType().Name} 0x{error.HResult:X8}"; }
    }
}
