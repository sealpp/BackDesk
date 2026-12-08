namespace BackDesk.Runtime;

internal sealed record BackendSettings
{
    public string Backend { get; init; } = "child";
    public string? DuoEndpoint { get; init; }
    public string? DuoTokenFile { get; init; }
    public string? DuoTemplate { get; init; }
    public string? DuoCoreBundle { get; init; }

    internal static string FilePath => Path.Combine(Paths.StateDirectory, "backend.json");

    internal static BackendSettings Load(string? path = null) =>
        Paths.Read<BackendSettings>(path ?? FilePath) ?? new BackendSettings();

    internal void Save(string? path = null)
    {
        if (Backend is not ("child" or "core" or "duo")) throw new ArgumentException("Backend must be child or core.");
        Paths.Save(path ?? FilePath, this);
    }
}

internal sealed record BackendSelection
{
    public string Backend { get; init; } = "child";
    public string Source { get; init; } = "default";
    public string? DuoEndpoint { get; init; }
    public string? DuoTokenFile { get; init; }
    public string? DuoTemplate { get; init; }
    public string? ConfigurationError { get; init; }
    public bool DuoSelected => Backend is "core" or "duo";
    public bool CoreSelected => Backend is "core" or "duo";

    internal static BackendSelection Load(string? path = null)
    {
        var settingsPath = path ?? BackendSettings.FilePath;
        var saved = BackendSettings.Load(settingsPath);
        var backend = saved.Backend;
        var source = File.Exists(settingsPath) ? "file" : "default";
        string? error = null;
        if (backend is not ("child" or "core" or "duo"))
        {
            error = "backend.json 中的 backend 必须是 child 或 core。";
            backend = "child";
        }

        var environmentBackend = Environment.GetEnvironmentVariable("BACKDESK_BACKEND");
        if (!string.IsNullOrWhiteSpace(environmentBackend))
        {
            var value = environmentBackend.Trim().ToLowerInvariant();
            if (value is "child" or "core" or "duo")
            {
                backend = value;
                source = "environment";
                error = null;
            }
            else error = "BACKDESK_BACKEND 必须是 child 或 core。";
        }
        else if (!File.Exists(settingsPath) && !string.IsNullOrWhiteSpace(CoreEnvironment("ENDPOINT")))
        {
            backend = "core";
            source = "environment-endpoint";
        }

        return new BackendSelection
        {
            Backend = backend,
            Source = source,
            DuoEndpoint = FirstNonWhiteSpace(CoreEnvironment("ENDPOINT"), saved.DuoEndpoint),
            DuoTokenFile = FirstNonWhiteSpace(CoreEnvironment("TOKEN_FILE"), saved.DuoTokenFile),
            DuoTemplate = FirstNonWhiteSpace(CoreEnvironment("TEMPLATE"), saved.DuoTemplate),
            ConfigurationError = error
        };
    }

    internal static string? CoreEnvironment(string suffix) =>
        FirstNonWhiteSpace(Environment.GetEnvironmentVariable("BACKDESK_CORE_" + suffix), Environment.GetEnvironmentVariable("BACKDESK_DUO_" + suffix));

    private static string? FirstNonWhiteSpace(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
