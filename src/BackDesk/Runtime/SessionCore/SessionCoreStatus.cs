using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BackDesk.Runtime.SessionCore;

internal static class SessionCoreStatusInspector
{
    internal static async Task<SessionCoreStatus> InspectAsync(CancellationToken cancel)
    {
        var installed = File.Exists(SessionCoreLayout.MetadataFile) || Directory.Exists(SessionCoreLayout.InstallDirectory);
        var serviceState = SessionCoreServiceState.Missing;
        int? pid = null;
        try
        {
            var query = SessionCoreServiceControl.Query(SessionCoreLayout.ServiceName);
            serviceState = query.State;
            pid = query.ProcessId;
        }
        catch (Win32Exception)
        {
            serviceState = SessionCoreServiceState.Unknown;
        }

        var tokenExists = File.Exists(SessionCoreLayout.UserTokenFile);
        var reachable = false;
        bool? authenticated = null;
        string? controlError = null;
        if (serviceState == SessionCoreServiceState.Running)
        {
            try
            {
                using var client = new HttpClient { BaseAddress = SessionCoreLayout.ControlUri, Timeout = TimeSpan.FromSeconds(2) };
                using var anonymous = await client.GetAsync("api/status", cancel).ConfigureAwait(false);
                reachable = true;
                if (anonymous.StatusCode == HttpStatusCode.Unauthorized)
                {
                    var token = SessionCoreTokens.ReadUserTokenFile(SessionCoreLayout.UserTokenFile);
                    if (token is not null)
                    {
                        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        using var response = await client.GetAsync("api/status", cancel).ConfigureAwait(false);
                        authenticated = response.StatusCode == HttpStatusCode.OK;
                        if (!authenticated.Value) controlError = "authenticated control status returned " + (int)response.StatusCode;
                    }
                    else controlError = tokenExists ? "control token is malformed or unreadable" : "control token file is missing";
                }
                else if (anonymous.StatusCode == HttpStatusCode.OK)
                {
                    authenticated = true;
                    controlError = "control plane accepted an anonymous request";
                }
                else controlError = "control status returned " + (int)anonymous.StatusCode;
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                controlError = error.GetType().Name;
            }
        }

        var mediation = TermServiceMediationManager.Inspect();
        var capabilities = new List<string> { "service-control-plane", "token-authentication", "managed-lifecycle", "ordinary-rdp-session", "direct-embedded-viewer" };
        var pendingCapabilities = new List<string>();
        if (mediation.Installed) capabilities.Add("termservice-mediation");
        else pendingCapabilities.Add("termservice-mediation");

        return new SessionCoreStatus
        {
            Installed = installed,
            ServiceExists = serviceState != SessionCoreServiceState.Missing,
            ServiceState = serviceState,
            ServicePid = pid,
            ServiceName = SessionCoreLayout.ServiceName,
            InstallDirectory = Directory.Exists(SessionCoreLayout.InstallDirectory) ? SessionCoreLayout.InstallDirectory : null,
            StateDirectory = Directory.Exists(SessionCoreLayout.MachineStateDirectory) ? SessionCoreLayout.MachineStateDirectory : null,
            ControlEndpoint = SessionCoreLayout.ControlUri.ToString(),
            TokenFileExists = tokenExists,
            ControlReachable = reachable,
            ControlAuthenticated = authenticated,
            ControlError = controlError,
            RequiresAdministratorForManagement = true,
            RequiresAdministratorForNormalUse = false,
            Capabilities = [.. capabilities],
            PendingCapabilities = [.. pendingCapabilities],
            TermServiceMediation = mediation
        };
    }
}

internal static class SessionCoreElevation
{
    internal static async Task<string> RunElevatedAsync(string operation, CancellationToken cancel)
    {
        if (operation is not ("install" or "uninstall" or "repair" or "mediation-install" or "mediation-restore")) throw new ArgumentException("Unsupported elevated SessionCore operation: " + operation);
        if (SessionCoreInstaller.IsAdministrator) return await RunElevatedChildAsync(operation, null, cancel).ConfigureAwait(false);

        var resultFile = Path.Combine(Path.GetTempPath(), "backdesk-session-core-" + Guid.NewGuid().ToString("N") + ".json");
        var arguments = "core manage-elevated " + operation + " --result " + Quote(resultFile);
        var start = new ProcessStartInfo
        {
            FileName = Paths.Executable,
            Arguments = arguments,
            Verb = "runas",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process? process;
        try { process = Process.Start(start); }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new DesktopException("session_core_elevation_cancelled", "已取消管理员权限请求；SessionCore 未执行系统配置更改。");
        }
        if (process is null) throw new DesktopException("session_core_elevation_failed", "无法启动 SessionCore 管理提权进程。");
        using (process)
        {
            await process.WaitForExitAsync(cancel).ConfigureAwait(false);
            if (!File.Exists(resultFile))
                throw new DesktopException("session_core_management_result_missing", "SessionCore 管理进程没有写入结构化结果，退出码 " + process.ExitCode + "。");
            return await File.ReadAllTextAsync(resultFile, cancel).ConfigureAwait(false);
        }
    }

    internal static async Task<string> RunElevatedChildAsync(string operation, string? resultFile, CancellationToken cancel)
    {
        object result = operation switch
        {
            "install" => SessionCoreInstaller.Install(),
            "uninstall" => SessionCoreInstaller.Uninstall(),
            "repair" => SessionCoreInstaller.Repair(),
            "mediation-install" => TermServiceMediationManager.Install(),
            "mediation-restore" => TermServiceMediationManager.Restore(),
            _ => throw new ArgumentException("Unsupported elevated SessionCore operation: " + operation)
        };
        var json = JsonSerializer.Serialize(result, Paths.Json);
        if (resultFile is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(resultFile)!);
            await File.WriteAllTextAsync(resultFile, json, cancel).ConfigureAwait(false);
        }
        return json;
    }

    private static string Quote(string value)
    {
        if (value.Length == 0) return "\"\"";
        if (!value.Any(char.IsWhiteSpace) && !value.Contains('"')) return value;
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
