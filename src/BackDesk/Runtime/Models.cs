using System.Text.Json.Serialization;

namespace BackDesk.Runtime;

internal sealed record DesktopState
{
    public string Phase { get; init; } = "stopped";
    public string Message { get; init; } = "桌面未启动";
    public string? ErrorCode { get; init; }
    public string? StartupStage { get; init; }
    public string? StartupAttempt { get; init; }
    public string Generation { get; init; } = Guid.NewGuid().ToString("N");
    public int ParentSessionId { get; init; } = Paths.ParentSessionId;
    public uint? ChildSessionId { get; init; }
    public int? RemoteSessionId { get; init; }
    public string Backend { get; init; } = "child";
    public string? AgentId { get; init; }
    public int CoreViewerPort { get; init; }
    [JsonIgnore]
    public string? CoreViewerKey { get; init; }
    public int? WorkerPid { get; init; }
    public InputMethodPreparation? InputMethod { get; init; }
    public int HostPid { get; init; }
    public bool ViewOnly { get; init; } = true;
    public bool Visible { get; init; }
    public bool RequiresExplicitStart { get; init; }
    public string DriverVersion { get; init; } = DriverDeployment.Lock.Version;
    public string BackdeskVersion { get; init; } = BuildInfo.Version;
    public DateTimeOffset ChangedAt { get; init; } = DateTimeOffset.UtcNow;
    public bool Ready => Phase == "ready";
}

internal sealed record EnvironmentRecord(uint ChildSessionId, string Generation, InputMethodPreparation? InputMethod = null);

internal sealed record StartupFailure(DateTimeOffset At, string? Attempt, string? Stage, string ErrorCode,
    string ExceptionType, int HResult, uint? ChildSessionId, int? WindowsSessionState, int RdpState, bool LoginCompleted,
    string? CaptureError = null);

internal sealed record DesktopSettings
{
    public int Width { get; init; } = 1600;
    public int Height { get; init; } = 900;
    public bool ShareClipboard { get; init; }
    public bool Audio { get; init; }
    public bool SkipStartupApps { get; init; } = true;
    public bool PreferSystemInputMethod { get; init; } = true;
    internal static DesktopSettings Load() => Paths.Read<DesktopSettings>(Path.Combine(Paths.StateDirectory, "settings.json")) ?? new();
    internal void Save()
    {
        if (Width < 800 || Width > 3840 || Height < 600 || Height > 2160) throw new ArgumentException("Unsupported desktop size.");
        Paths.Save(Path.Combine(Paths.StateDirectory, "settings.json"), this);
    }
}

internal sealed record ViewerSettings
{
    public bool AllowUpscaling { get; init; }
    internal static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BackDesk", "viewer-settings", Paths.Channel + ".json");
    internal static ViewerSettings Load() => Paths.Read<ViewerSettings>(FilePath) ?? new();
    internal void Save() => Paths.Save(FilePath, this);
}

internal sealed class DesktopException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}
