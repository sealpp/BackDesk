namespace BackDesk.Runtime;

internal sealed record BackendSettings
{
    public string Backend { get; init; } = "child";
    public string? CoreEndpoint { get; init; }
    public string? CoreTokenFile { get; init; }
    public string? CoreTemplate { get; init; }
    public string? CoreBundle { get; init; }

    internal static string FilePath => Path.Combine(Paths.StateDirectory, "backend.json");

    internal static BackendSettings Load(string? path = null) =>
        Paths.Read<BackendSettings>(path ?? FilePath) ?? new BackendSettings();

    internal void Save(string? path = null)
    {
        if (Backend is not ("child" or "core")) throw new ArgumentException("Backend must be child or core.");
        Paths.Save(path ?? FilePath, this);
    }
}

internal sealed record BackendSelection
{
    public string Backend { get; init; } = "child";
    public string Source { get; init; } = "default";
    public string? CoreEndpoint { get; init; }
    public string? CoreTokenFile { get; init; }
    public string? CoreTemplate { get; init; }
    public string? ConfigurationError { get; init; }
    public bool CoreSelected => Backend is "core";

    internal static BackendSelection Load(string? path = null)
    {
        var settingsPath = path ?? BackendSettings.FilePath;
        var saved = BackendSettings.Load(settingsPath);
        var backend = saved.Backend;
        var source = File.Exists(settingsPath) ? "file" : "default";
        string? error = null;
        if (backend is not ("child" or "core"))
        {
            error = "backend.json 中的 backend 必须是 child 或 core。";
            backend = "child";
        }

        var environmentBackend = Environment.GetEnvironmentVariable("BACKDESK_BACKEND");
        if (!string.IsNullOrWhiteSpace(environmentBackend))
        {
            var value = environmentBackend.Trim().ToLowerInvariant();
            if (value is "child" or "core")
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
            CoreEndpoint = FirstNonWhiteSpace(CoreEnvironment("ENDPOINT"), saved.CoreEndpoint),
            CoreTokenFile = FirstNonWhiteSpace(CoreEnvironment("TOKEN_FILE"), saved.CoreTokenFile),
            CoreTemplate = FirstNonWhiteSpace(CoreEnvironment("TEMPLATE"), saved.CoreTemplate),
            ConfigurationError = error
        };
    }

    internal static string? CoreEnvironment(string suffix) =>
        Environment.GetEnvironmentVariable("BACKDESK_CORE_" + suffix);

    private static string? FirstNonWhiteSpace(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
