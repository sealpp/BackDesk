using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BackDesk.Runtime;

internal static class CoreCommand
{
    private const string PowerShell = @"C:\Program Files\PowerShell\7\pwsh.exe";

    internal static async Task<int> RunAsync(string[] arguments, TextWriter stdout, CancellationToken cancel)
    {
        if (arguments.Length == 0) throw new ArgumentException("Core expects: status [--bundle <path>] | install --bundle <path> | upgrade --bundle <path> | uninstall [--bundle <path>] | rotate-token");
        var operation = arguments[0];
        if (operation is not ("status" or "install" or "upgrade" or "uninstall" or "rotate-token")) throw new ArgumentException("Unknown core operation: " + operation);
        string? bundle = null;
        for (int i = 1; i < arguments.Length; i++)
        {
            if (arguments[i] == "--bundle" && i + 1 < arguments.Length) bundle = arguments[++i];
            else throw new ArgumentException("Unknown core argument: " + arguments[i]);
        }

        if (operation == "rotate-token")
        {
            if (bundle is not null) throw new ArgumentException("core rotate-token does not use --bundle.");
            return await RotateTokenAsync(stdout, cancel).ConfigureAwait(false);
        }

        var settings = BackendSettings.Load();
        bundle = FirstNonWhiteSpace(bundle, Environment.GetEnvironmentVariable("BACKDESK_DUO_CORE_BUNDLE"), settings.DuoCoreBundle);
        if (operation is "install" or "upgrade" && bundle is null) throw new ArgumentException("core " + operation + " requires --bundle <agent-core bundle path>.");
        if (bundle is null) throw new DesktopException("duo_core_bundle_missing", "未配置 DuoCore bundle；请先使用 core install --bundle 或 backend configure-duo --core-bundle。");
        bundle = Path.GetFullPath(bundle);
        var manager = Environment.GetEnvironmentVariable("BACKDESK_DUO_CORE_MANAGER");
        if (string.IsNullOrWhiteSpace(manager)) manager = Path.Combine(bundle, "tools", "manage_agent_core.ps1");
        if (!File.Exists(manager)) throw new DesktopException("duo_core_manager_missing", "DuoCore 管理脚本不存在：" + manager);
        if (!File.Exists(PowerShell)) throw new DesktopException("pwsh_missing", "需要 PowerShell 7：" + PowerShell);

        var output = await RunManagerAsync(manager, operation, bundle, cancel).ConfigureAwait(false);
        await stdout.WriteLineAsync(output.Text).ConfigureAwait(false);
        if (output.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(output.Error) ? output.Text : output.Error;
            throw new DesktopException("duo_core_management_failed", "DuoCore " + operation + " 失败：" + detail);
        }

        if (operation is "install" or "upgrade") UpdateAfterInstall(output.Text, bundle);
        else if (operation == "uninstall")
        {
            var current = BackendSettings.Load();
            (current with { Backend = "child" }).Save();
        }
        return 0;
    }

    private static async Task<int> RotateTokenAsync(TextWriter stdout, CancellationToken cancel)
    {
        var options = DuoControlOptions.Load();
        if (options.EndpointError is not null) throw new DesktopException("duo_control_endpoint_invalid", options.EndpointError);
        if (options.Endpoint is null) throw new DesktopException("duo_control_endpoint_missing", "未配置 Duo endpoint；请先安装或配置 DuoCore。");
        if (options.TokenError is not null) throw new DesktopException("duo_control_token_missing", options.TokenError);
        if (options.TokenSource != "file")
            throw new DesktopException("duo_token_rotation_requires_file", "core rotate-token 要求当前认证来自 token 文件；请先移除 BACKDESK_DUO_TOKEN 环境变量。");
        using var client = new HttpClient { BaseAddress = options.Endpoint, Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        using var response = await client.PostAsync("api/control/token/rotate", null, cancel).ConfigureAwait(false);
        var text = (await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false)).Trim();
        if (response.IsSuccessStatusCode)
        {
            await stdout.WriteLineAsync(text).ConfigureAwait(false);
            return 0;
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new DesktopException("duo_control_unauthorized", "DuoCore 拒绝了当前控制 token；请检查 token 文件或服务状态。");
        throw new DesktopException("duo_token_rotation_failed", "DuoCore token 轮换失败：" + text);
    }

    private static async Task<(int ExitCode, string Text, string Error)> RunManagerAsync(string manager, string operation, string bundle, CancellationToken cancel)
    {
        var start = new ProcessStartInfo
        {
            FileName = PowerShell,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(manager);
        start.ArgumentList.Add("-Operation");
        start.ArgumentList.Add(operation);
        start.ArgumentList.Add("-BundleDirectory");
        start.ArgumentList.Add(bundle);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start PowerShell.");
        var text = process.StandardOutput.ReadToEndAsync(cancel);
        var error = process.StandardError.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel).ConfigureAwait(false);
        return (process.ExitCode, (await text).Trim(), (await error).Trim());
    }

    private static void UpdateAfterInstall(string text, string bundle)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var endpoint = root.GetProperty("endpoint").GetString();
        var tokenFile = root.GetProperty("tokenFile").GetString();
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(tokenFile)) throw new InvalidDataException("DuoCore install result did not include endpoint/tokenFile.");
        var current = BackendSettings.Load();
        (current with
        {
            Backend = "duo",
            DuoEndpoint = endpoint,
            DuoTokenFile = tokenFile,
            DuoCoreBundle = bundle
        }).Save();
    }

    private static string? FirstNonWhiteSpace(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
