using System.Text.Json;
using BackDesk.Runtime.SessionCore;

namespace BackDesk.Runtime;

internal static class CoreCommand
{
    internal static async Task<int> RunAsync(string[] arguments, TextWriter stdout, CancellationToken cancel)
    {
        if (arguments.Length == 0)
            throw new ArgumentException("Core expects: status | install | uninstall | repair | rotate-token | mediation status|precheck|install|restore | manage-elevated install|uninstall|repair|mediation-install|mediation-restore --result <file>");
        var operation = arguments[0];

        if (operation == "status")
        {
            RejectExtra(arguments, 1);
            var status = await SessionCoreStatusInspector.InspectAsync(cancel).ConfigureAwait(false);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(status, Paths.Json)).ConfigureAwait(false);
            return status.ServiceState == SessionCoreServiceState.Running || !status.Installed ? 0 : 1;
        }

        if (operation == "mediation")
        {
            if (arguments.Length < 2) throw new ArgumentException("core mediation requires status, precheck, install, or restore.");
            var mediationOperation = arguments[1];
            if (mediationOperation == "status")
            {
                RejectExtra(arguments, 2);
                var status = TermServiceMediationManager.Inspect();
                await stdout.WriteLineAsync(JsonSerializer.Serialize(status, Paths.Json)).ConfigureAwait(false);
                return 0;
            }
            if (mediationOperation == "precheck")
            {
                RejectExtra(arguments, 2);
                var precheck = TermServiceMediationManager.Evaluate();
                await stdout.WriteLineAsync(JsonSerializer.Serialize(precheck, Paths.Json)).ConfigureAwait(false);
                return 0;
            }
            if (mediationOperation is "install" or "restore")
            {
                RejectExtra(arguments, 2);
                var json = await SessionCoreElevation.RunElevatedAsync("mediation-" + mediationOperation, cancel).ConfigureAwait(false);
                await stdout.WriteLineAsync(json).ConfigureAwait(false);
                return JsonDocument.Parse(json).RootElement.GetProperty("succeeded").GetBoolean() ? 0 : 1;
            }
            throw new ArgumentException("Unknown core mediation operation: " + mediationOperation);
        }

        if (operation is "install" or "uninstall" or "repair")
        {
            RejectExtra(arguments, 1);
            var json = await SessionCoreElevation.RunElevatedAsync(operation, cancel).ConfigureAwait(false);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
            var succeeded = JsonDocument.Parse(json).RootElement.GetProperty("succeeded").GetBoolean();
            if (succeeded) UpdateBackendAfterManagement(operation);
            return succeeded ? 0 : 1;
        }

        if (operation == "manage-elevated")
        {
            if (arguments.Length < 2) throw new ArgumentException("core manage-elevated requires an operation.");
            var elevatedOperation = arguments[1];
            string? resultFile = null;
            for (int i = 2; i < arguments.Length; i++)
            {
                if (arguments[i] == "--result" && i + 1 < arguments.Length) resultFile = arguments[++i];
                else throw new ArgumentException("Unknown core manage-elevated argument: " + arguments[i]);
            }
            var json = await SessionCoreElevation.RunElevatedChildAsync(elevatedOperation, resultFile, cancel).ConfigureAwait(false);
            if (resultFile is null) await stdout.WriteLineAsync(json).ConfigureAwait(false);
            return JsonDocument.Parse(json).RootElement.GetProperty("succeeded").GetBoolean() ? 0 : 1;
        }

        if (operation == "rotate-token")
        {
            RejectExtra(arguments, 1);
            return await RotateTokenAsync(stdout, cancel).ConfigureAwait(false);
        }

        throw new ArgumentException("Unknown core operation: " + operation);
    }

    private static void RejectExtra(string[] arguments, int count)
    {
        if (arguments.Length != count) throw new ArgumentException("Unexpected core argument: " + arguments[count]);
    }

    private static void UpdateBackendAfterManagement(string operation)
    {
        var settings = BackendSettings.Load();
        if (operation == "install")
        {
            (settings with
            {
                Backend = "core",
                DuoEndpoint = SessionCoreLayout.ControlUri.ToString(),
                DuoTokenFile = SessionCoreLayout.UserTokenFile,
                DuoTemplate = null,
                DuoCoreBundle = null
            }).Save();
        }
        else if (operation == "uninstall" && settings.Backend is "core" or "duo")
        {
            (settings with { Backend = "child" }).Save();
        }
    }

    private static Task<int> RotateTokenAsync(TextWriter stdout, CancellationToken cancel) =>
        RotateTokenAsync(stdout, SessionCoreLayout.ControlUri, SessionCoreLayout.UserTokenFile, cancel);

    internal static async Task<int> RotateTokenAsync(TextWriter stdout, Uri endpoint, string tokenFile, CancellationToken cancel)
    {
        var token = SessionCoreTokens.ReadUserTokenFile(tokenFile)
            ?? throw new DesktopException("session_core_token_missing", "SessionCore 用户控制 token 缺失、畸形或不可读；请检查安装状态。");
        using var client = new HttpClient { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await client.PostAsync("api/control/token/rotate", null, cancel).ConfigureAwait(false);
        var text = (await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false)).Trim();
        if (response.IsSuccessStatusCode)
        {
            await stdout.WriteLineAsync(text).ConfigureAwait(false);
            return 0;
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new DesktopException("session_core_control_unauthorized", "SessionCore 拒绝了当前控制 token；请检查 token 文件或服务状态。");
        throw new DesktopException("session_core_token_rotation_failed", "SessionCore token 轮换失败：" + text);
    }
}
