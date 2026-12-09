using System.Security.Principal;
using System.Text.Json.Serialization;

namespace BackDesk.Runtime.SessionCore;

internal static class SessionCoreLayout
{
    internal const string ServiceName = "BackDeskSessionCore";
    internal const string ServiceDisplayName = "BackDesk SessionCore";
    internal const string ServiceDescription = "Hosts BackDesk independent Windows sessions and their local control plane.";
    internal const int DefaultControlPort = 38299;

    internal static string InstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BackDeskSessionCore");
    internal static string MachineStateDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BackDesk", "SessionCore");
    internal static string RegistryKeyPath => @"SOFTWARE\BackDesk\SessionCore";
    internal static string MetadataFile => Path.Combine(MachineStateDirectory, "installation.json");
    internal static string ServiceSettingsFile => Path.Combine(MachineStateDirectory, "service-settings.json");
    internal static string TransactionJournalFile => Path.Combine(MachineStateDirectory, "system-transaction.json");
    internal static string MediationStateFile => Path.Combine(MachineStateDirectory, "termservice-mediation.json");
    internal static string MediationDll => Path.Combine(InstallDirectory, "backdesk-termsvc-mediation.dll");
    internal static string UserTokenFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackDesk", "session-core-token");
    internal static string UserTokenOwnerSid => WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
    internal static Uri ControlUri { get; } = new($"http://127.0.0.1:{DefaultControlPort}/");
    internal static string ServiceExecutable => Path.Combine(InstallDirectory, "BackDesk.exe");
}

internal sealed record SessionCoreInstallation
{
    public int Schema { get; init; } = 1;
    public string Product { get; init; } = "BackDesk SessionCore";
    public required string Version { get; init; }
    public required string InstallDirectory { get; init; }
    public required string StateDirectory { get; init; }
    public required string ServiceName { get; init; }
    public required string ServiceExecutable { get; init; }
    public required string TokenFile { get; init; }
    public required string TokenOwnerSid { get; init; }
    public required string ControlEndpoint { get; init; }
    public SessionCoreManagedAccount[] Accounts { get; init; } = [];
    public required string InstalledAt { get; init; }
}

internal sealed record SessionCoreServiceSettings
{
    public int Schema { get; init; } = 1;
    public string ControlAddress { get; init; } = "127.0.0.1";
    public int ControlPort { get; init; } = SessionCoreLayout.DefaultControlPort;
    public required string ControlTokenSha256 { get; init; }
    public required string ControlTokenFile { get; init; }
    public required string ControlTokenOwnerSid { get; init; }
    public required string StateDirectory { get; init; }
    public required string InstallDirectory { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<SessionCoreServiceState>))]
internal enum SessionCoreServiceState
{
    Missing,
    Stopped,
    StartPending,
    Running,
    StopPending,
    Paused,
    Unknown
}

internal sealed record SessionCoreStatus
{
    public required bool Installed { get; init; }
    public required bool ServiceExists { get; init; }
    public required SessionCoreServiceState ServiceState { get; init; }
    public int? ServicePid { get; init; }
    public required string ServiceName { get; init; }
    public string? InstallDirectory { get; init; }
    public string? StateDirectory { get; init; }
    public string? ControlEndpoint { get; init; }
    public bool TokenFileExists { get; init; }
    public bool ControlReachable { get; init; }
    public bool? ControlAuthenticated { get; init; }
    public string? ControlError { get; init; }
    public bool RequiresAdministratorForManagement { get; init; } = true;
    public bool RequiresAdministratorForNormalUse { get; init; }
    public string[] Capabilities { get; init; } = [];
    public string[] PendingCapabilities { get; init; } = [];
    public TermServiceMediationStatus? TermServiceMediation { get; init; }
}
