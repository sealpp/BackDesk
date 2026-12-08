using System.Text.Json;

namespace BackDesk.Runtime;

internal static class BackendCommand
{
    internal static async Task<int> RunAsync(string[] arguments, TextWriter stdout, CancellationToken cancel)
    {
        if (arguments.Length == 0 || arguments is ["show"])
        {
            var selection = BackendSelection.Load();
            var duo = await DuoBackendDiagnostics.InspectAsync(cancel).ConfigureAwait(false);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                selection.Backend,
                selection.Source,
                selection.ConfigurationError,
                selection.DuoEndpoint,
                selection.DuoTokenFile,
                selection.DuoTemplate,
                duoBackend = duo
            }, Paths.Json)).ConfigureAwait(false);
            return selection.ConfigurationError is null ? 0 : 1;
        }

        if (arguments is ["use", var backend])
        {
            if (backend is not ("child" or "duo")) throw new ArgumentException("Backend must be child or duo.");
            var settings = BackendSettings.Load() with { Backend = backend };
            settings.Save();
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { changed = true, backend, settingsFile = BackendSettings.FilePath }, Paths.Json)).ConfigureAwait(false);
            return 0;
        }

        if (arguments.Length != 0 && arguments[0] == "configure-duo")
        {
            string? endpoint = null, tokenFile = null, template = null, coreBundle = null;
            for (int i = 1; i < arguments.Length; i++)
            {
                string RequireValue()
                {
                    if (++i >= arguments.Length) throw new ArgumentException("Missing value for " + arguments[i - 1]);
                    return arguments[i];
                }
                switch (arguments[i])
                {
                    case "--endpoint": endpoint = RequireValue(); break;
                    case "--token-file": tokenFile = RequireValue(); break;
                    case "--template": template = RequireValue(); break;
                    case "--core-bundle": coreBundle = RequireValue(); break;
                    default: throw new ArgumentException("Unknown backend argument: " + arguments[i]);
                }
            }
            if (string.IsNullOrWhiteSpace(endpoint) || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || !DuoControlOptions.IsLoopback(uri.Host))
                throw new ArgumentException("Duo endpoint must be a loopback HTTP/HTTPS address.");
            if (!string.IsNullOrWhiteSpace(tokenFile)) tokenFile = Path.GetFullPath(tokenFile);
            var existing = BackendSettings.Load();
            var settings = (existing with
            {
                Backend = "duo", DuoEndpoint = uri.ToString(), DuoTokenFile = tokenFile, DuoTemplate = template,
                DuoCoreBundle = string.IsNullOrWhiteSpace(coreBundle) ? existing.DuoCoreBundle : Path.GetFullPath(coreBundle)
            });
            settings.Save();
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                changed = true,
                backend = "duo",
                endpoint = settings.DuoEndpoint,
                tokenFile = settings.DuoTokenFile,
                template = settings.DuoTemplate,
                coreBundle = settings.DuoCoreBundle,
                tokenStored = false,
                settingsFile = BackendSettings.FilePath
            }, Paths.Json)).ConfigureAwait(false);
            return 0;
        }

        throw new ArgumentException("Backend expects: show | use child|duo | configure-duo --endpoint <loopback-uri> [--token-file <path>] [--template <name>] [--core-bundle <path>]");
    }
}
