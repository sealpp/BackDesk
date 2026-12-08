using System.Diagnostics;
using System.Text.Json;

namespace BackDesk.Runtime;

internal static class CoreCommand
{
    private const string PowerShell = @"C:\Program Files\PowerShell\7\pwsh.exe";

    internal static async Task<int> RunAsync(string[] arguments, TextWriter stdout, CancellationToken cancel)
    {
        if (arguments.Length == 0) throw new ArgumentException("Core expects: status [--bundle <path>] | install --bundle <path> | uninstall [--bundle <path>]");
        var operation = arguments[0];
        if (operation is not ("status" or "install" or "uninstall")) throw new ArgumentException("Unknown core operation: " + operation);
        string? bundle = null;
        for (int i = 1; i < arguments.Length; i++)
        {
            if (arguments[i] == "--bundle" && i + 1 < arguments.Length) bundle = arguments[++i];
            else throw new ArgumentException("Unknown core argument: " + arguments[i]);
        }

        var settings = BackendSettings.Load();
        bundle = FirstNonWhiteSpace(bundle, Environment.GetEnvironmentVariable("BACKDESK_DUO_CORE_BUNDLE"), settings.DuoCoreBundle);
        if (operation == "install" && bundle is null) throw new ArgumentException("core install requires --bundle <agent-core bundle path>.");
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

        if (operation == "install") UpdateAfterInstall(output.Text, bundle);
        else if (operation == "uninstall")
        {
            var current = BackendSettings.Load();
            (current with { Backend = "child" }).Save();
        }
        return 0;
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
        var installedBundle = root.TryGetProperty("coreBundle", out var installedBundleElement) ? installedBundleElement.GetString() : null;
        var current = BackendSettings.Load();
        (current with
        {
            Backend = "duo",
            DuoEndpoint = endpoint,
            DuoTokenFile = tokenFile,
            DuoCoreBundle = string.IsNullOrWhiteSpace(installedBundle) ? bundle : installedBundle
        }).Save();
    }

    private static string? FirstNonWhiteSpace(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
