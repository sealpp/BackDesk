using System.Text.Json;
using BackDesk.Runtime.SessionCore;

namespace BackDesk.Runtime;

internal static class BackendCommand
{
    internal static async Task<int> RunAsync(string[] arguments, TextWriter stdout, CancellationToken cancel)
    {
        if (arguments.Length == 0 || arguments is ["show"])
        {
            var selection = BackendSelection.Load();
            var core = await CoreBackendDiagnostics.InspectAsync(cancel).ConfigureAwait(false);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                selection.Backend,
                selection.Source,
                selection.ConfigurationError,
                coreEndpoint = selection.CoreEndpoint,
                coreTokenFile = selection.CoreTokenFile,
                coreTemplate = selection.CoreTemplate,
                coreBackend = core
            }, Paths.Json)).ConfigureAwait(false);
            return selection.ConfigurationError is null ? 0 : 1;
        }

        if (arguments is ["use", var backend])
        {
            if (backend is not ("child" or "core")) throw new ArgumentException("Backend must be child or core.");
            var canonical = backend == "core" ? "core" : backend;
            var settings = BackendSettings.Load() with { Backend = canonical };
            settings.Save();
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { changed = true, backend = canonical, legacyAlias = backend == "core", settingsFile = BackendSettings.FilePath }, Paths.Json)).ConfigureAwait(false);
            return 0;
        }

        if (arguments.Length != 0 && arguments[0] is "configure-core" or "configure-core")
        {
            string? endpoint = null, tokenFile = null, template = null;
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
                    default: throw new ArgumentException("Unknown backend argument: " + arguments[i]);
                }
            }
            endpoint ??= SessionCoreLayout.ControlUri.ToString();
            tokenFile ??= SessionCoreLayout.UserTokenFile;
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || !CoreControlOptions.IsLoopback(uri.Host))
                throw new ArgumentException("Core endpoint must be a loopback HTTP/HTTPS address.");
            tokenFile = Path.GetFullPath(tokenFile);
            var existing = BackendSettings.Load();
            var settings = existing with
            {
                Backend = "core",
                CoreEndpoint = uri.ToString(),
                CoreTokenFile = tokenFile,
                CoreTemplate = template,
                CoreBundle = null
            };
            settings.Save();
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                changed = true,
                backend = "core",
                endpoint = settings.CoreEndpoint,
                tokenFile = settings.CoreTokenFile,
                template = settings.CoreTemplate,
                tokenStored = false,
                settingsFile = BackendSettings.FilePath
            }, Paths.Json)).ConfigureAwait(false);
            return 0;
        }

        throw new ArgumentException("Backend expects: show | use child|core | configure-core [--endpoint <loopback-uri>] [--token-file <path>] [--template <name>]");
    }
}
