using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BackDesk.Runtime.SessionCore;

namespace BackDesk.Runtime;

/// <summary>
/// Optional client for the reconstructed SYSTEM session broker. It is enabled
/// only when BACKDESK_CORE_ENDPOINT points at a loopback SessionCore control API;
/// otherwise the existing Child Session backend remains unchanged.
/// </summary>
internal sealed class CoreAgentClient : IDesktopClient, IAsyncDisposable
{
    internal sealed record Snapshot(string AgentId, string InstanceName, Guid Attempt,
        string TransportGeneration, uint? SessionId, int Phase, string? Failure,
        string? UserName, string? Domain, string? Password, int Width, int Height);

    internal sealed record CoreConnectionInfo(string UserName, string Domain, string Password, int Width, int Height);

    private readonly HttpClient http;
    private readonly string agentId;
    private readonly string? template;
    private readonly string? endpointError;
    private readonly string? controlTokenError;
    private long requestId;
    private Snapshot? snapshot;
    private string? initializedGeneration;
    private int disposed;

    internal CoreConnectionInfo? Connection => snapshot is { UserName: not null, Password: not null } value
        ? new CoreConnectionInfo(value.UserName!, value.Domain ?? "", value.Password!, value.Width, value.Height)
        : null;

    private CoreAgentClient(Uri endpoint, string? template, string? controlToken, string? endpointError, string? controlTokenError, string? agentIdOverride)
    {
        http = new HttpClient { BaseAddress = endpoint, Timeout = TimeSpan.FromMinutes(3) };
        if (controlToken is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", controlToken);
        agentId = EffectiveAgentId(agentIdOverride);
        this.template = template;
        this.endpointError = endpointError;
        this.controlTokenError = controlTokenError;
    }

    internal static string EffectiveAgentId(string? agentIdOverride = null)
    {
        if (string.IsNullOrWhiteSpace(agentIdOverride)) agentIdOverride = Environment.GetEnvironmentVariable("BACKDESK_CORE_AGENT_ID");
        if (!string.IsNullOrWhiteSpace(agentIdOverride)) return agentIdOverride.Trim();
        return Paths.Channel == "main" ? "backdesk-main" : "backdesk-" + Paths.Channel;
    }

    internal static CoreAgentClient? TryCreate(string? agentIdOverride = null)
    {
        var selection = BackendSelection.Load();
        if (selection.ConfigurationError is not null)
            throw new DesktopException("backend_configuration_invalid", selection.ConfigurationError);
        if (!selection.CoreSelected) return null;
        var options = CoreControlOptions.Load();
        if (options.Endpoint is null)
        {
            var endpointError = options.EndpointError ?? "core 后端需要 loopback BACKDESK_CORE_ENDPOINT。";
            return new CoreAgentClient(new Uri("http://127.0.0.1/"), selection.CoreTemplate, null, endpointError, null, agentIdOverride);
        }
        return new CoreAgentClient(options.Endpoint, selection.CoreTemplate,
            options.HasValidToken ? options.Token : null, null, options.TokenError, agentIdOverride);
    }

    internal static async Task<Snapshot[]> ListAsync(CancellationToken cancel)
    {
        await using var probe = TryCreate();
        if (probe is null) return [];
        probe.RequireValidConfiguration();
        var response = await probe.http.GetAsync("api/agents", cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<Snapshot[]>(Paths.Json, cancel).ConfigureAwait(false) ?? [];
    }

    internal async Task<byte[]?> CaptureAsync(CancellationToken cancel)
    {
        RequireValidConfiguration();
        await StatusAsync(cancel).ConfigureAwait(false);
        if (snapshot is null || snapshot.Phase != 6) return null;
        await EnsureInitializedAsync(cancel).ConfigureAwait(false);
        var result = await CallAsync("get_desktop_state", new JsonObject(), cancel).ConfigureAwait(false);
        if (result["content"] is not JsonArray content) return null;
        foreach (var item in content)
        {
            if (item is not JsonObject entry) continue;
            if (!string.Equals(entry["type"]?.GetValue<string>(), "image", StringComparison.Ordinal)) continue;
            var data = entry["data"]?.GetValue<string>();
            if (string.IsNullOrEmpty(data)) continue;
            try { return Convert.FromBase64String(data); }
            catch (FormatException) { return null; }
        }
        return null;
    }

    private void RequireValidConfiguration()
    {
        if (endpointError is not null) throw new DesktopException("core_control_endpoint_invalid", endpointError);
        if (controlTokenError is not null) throw new DesktopException("core_control_token_missing", controlTokenError);
    }

    public async Task<DesktopState> StatusAsync(CancellationToken cancel)
    {
        RequireValidConfiguration();
        var response = await http.GetAsync("api/agents", cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        var values = await response.Content.ReadFromJsonAsync<Snapshot[]>(Paths.Json, cancel).ConfigureAwait(false) ?? [];
        snapshot = values.SingleOrDefault(value => string.Equals(value.AgentId, agentId, StringComparison.Ordinal));
        var state = WithLocalUserControl(ToState(snapshot));
        if (snapshot is null && File.Exists(StopMarkerFile))
            state = state with { AgentId = agentId, RequiresExplicitStart = true, Message = "Core 桌面已停止。请显式启动后再继续。" };
        if (snapshot is not null) ClearStopMarker();
        return state;
    }

    public Task<DesktopState> ShowAsync(CancellationToken cancel) => StatusAsync(cancel);

    internal async Task<SessionCoreStartupItemsSnapshot> StartupItemsAsync(CancellationToken cancel)
    {
        RequireValidConfiguration();
        using var response = await http.GetAsync("api/startup-items", cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<SessionCoreStartupItemsSnapshot>(Paths.Json, cancel).ConfigureAwait(false)
            ?? throw new IOException("SessionCore returned an empty startup item response.");
    }

    internal async Task<SessionCoreStartupItemsSnapshot> SaveStartupItemsAsync(SessionCoreStartupConfiguration configuration, CancellationToken cancel)
    {
        RequireValidConfiguration();
        using var content = JsonContent.Create(configuration, options: Paths.Json);
        using var response = await http.PostAsync("api/startup-items", content, cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<SessionCoreStartupItemsSnapshot>(Paths.Json, cancel).ConfigureAwait(false)
            ?? throw new IOException("SessionCore returned an empty startup item response.");
    }

    public async Task<DesktopState> StartAsync(CancellationToken cancel)
    {
        // Returns as soon as the agent exists and viewer connection info is
        // available. The embedded viewer connection itself creates or resumes
        // the Windows session, so the caller connects it next and then awaits
        // WaitReadyAsync for the in-session worker to become reachable.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        RequireValidConfiguration();
        ClearStopMarker();
        await StatusAsync(cancel).ConfigureAwait(false);
        if (snapshot is not null && snapshot.Phase == 11)
        {
            try { await StopAsync(cancel).ConfigureAwait(false); }
            catch (Exception error) when (error is HttpRequestException or IOException or DesktopException)
            { Log.Error("faulted core agent cleanup", error); }
            ClearStopMarker();
            await StatusAsync(cancel).ConfigureAwait(false);
        }
        if (snapshot is null)
        {
            var body = template is null ? null : JsonContent.Create(new { template });
            using var response = await http.PostAsync("api/agents/" + Uri.EscapeDataString(agentId) + "/start", body, cancel).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
            snapshot = await response.Content.ReadFromJsonAsync<Snapshot>(Paths.Json, cancel).ConfigureAwait(false)
                ?? throw new IOException("SessionCore returned an empty Agent session");
        }
        return ToState(snapshot);
    }

    public async Task<DesktopState> WaitReadyAsync(CancellationToken cancel)
    {
        var waitUntil = DateTimeOffset.UtcNow.AddSeconds(150);
        while (DateTimeOffset.UtcNow < waitUntil)
        {
            cancel.ThrowIfCancellationRequested();
            await StatusAsync(cancel).ConfigureAwait(false);
            if (snapshot is null) throw new DesktopException("core_desktop_lost", "Core 桌面在启动过程中消失。");
            if (snapshot.Phase == 6) break;
            if (snapshot.Phase == 11)
                throw new DesktopException("core_desktop_not_ready", "Core 桌面启动失败" +
                    (string.IsNullOrWhiteSpace(snapshot.Failure) ? "。" : "：" + snapshot.Failure));
            await Task.Delay(500, cancel).ConfigureAwait(false);
        }
        if (snapshot is null || snapshot.Phase != 6) throw new DesktopException("core_desktop_not_ready", "Core 桌面已在启动，但等待就绪超时。");
        await EnsureInitializedAsync(cancel).ConfigureAwait(false);
        return ToState(snapshot);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancel)
    {
        if (snapshot is null || initializedGeneration == snapshot.TransportGeneration) return;
        await SendAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "BackDesk", ["version"] = BuildInfo.Version }
        }, cancel).ConfigureAwait(false);
        await SendNotificationAsync("notifications/initialized", cancel).ConfigureAwait(false);
        initializedGeneration = snapshot.TransportGeneration;
    }

    public async Task<DesktopState> StopAsync(CancellationToken cancel)
    {
        if (snapshot is null) await StatusAsync(cancel).ConfigureAwait(false);
        if (snapshot is null) return new DesktopState { Backend = "core", AgentId = agentId, Message = "桌面已结束", RequiresExplicitStart = true };
        RequireValidConfiguration();
        using var response = await http.PostAsync("api/agents/" + Uri.EscapeDataString(agentId) + "/stop", null, cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        snapshot = null;
        MarkStopped();
        return new DesktopState { Backend = "core", AgentId = agentId, Message = "桌面已结束", RequiresExplicitStart = true };
    }

    internal async Task<JsonObject> CallAsync(string name, JsonObject args, CancellationToken cancel)
    {
        var result = await SendAsync("tools/call", new JsonObject
        {
            ["name"] = name,
            ["arguments"] = args.DeepClone()
        }, cancel).ConfigureAwait(false);
        if (result["result"] is JsonObject toolResult) return toolResult.DeepClone().AsObject();
        return BackDesk.Mcp.McpServer.Text(result["error"]?["message"]?.GetValue<string>() ?? "Cua returned an invalid response.", true, "cua_error");
    }

    public Task<IAsyncDisposable> HoldOperationAsync(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (LocalUserControlActive())
            throw new DesktopException("user_control", "The user is controlling the desktop. Hand it back before continuing.");
        var lease = CoreInputLease.TryAcquire(agentId)
            ?? throw new DesktopException("desktop_busy", "Another operator or AI operation is using the Core desktop.");
        return Task.FromResult<IAsyncDisposable>(lease);
    }

    private DesktopState WithLocalUserControl(DesktopState state)
    {
        if (!LocalUserControlActive()) return state;
        return state with { ViewOnly = false, Message = "用户正在接管 Core 桌面。请先交还。" };
    }

    private bool LocalUserControlActive()
    {
        if (snapshot is null) return false;
        DesktopState? host;
        try { host = Paths.Read<DesktopState>(Paths.MainStateFile); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        if (host is null || host.Backend != "core" || host.AgentId != agentId || host.ViewOnly || !host.Ready || host.HostPid <= 0) return false;
        if (!string.IsNullOrEmpty(host.Generation) && host.Generation != snapshot.TransportGeneration) return false;
        if (host.RemoteSessionId is int hostSession && snapshot.SessionId is uint serviceSession && hostSession != checked((int)serviceSession)) return false;
        try
        {
            using var process = Process.GetProcessById(host.HostPid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private string StopMarkerFile => Path.Combine(Paths.StateDirectory,
        "core-agent-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(agentId))).ToLowerInvariant() + ".stopped");

    private void MarkStopped()
    {
        try
        {
            Directory.CreateDirectory(Paths.StateDirectory);
            File.WriteAllText(StopMarkerFile, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ClearStopMarker()
    {
        try { if (File.Exists(StopMarkerFile)) File.Delete(StopMarkerFile); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task<JsonObject> SendAsync(string method, JsonObject parameters, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = "bd-agent-" + Interlocked.Increment(ref requestId),
            ["method"] = method,
            ["params"] = parameters
        };
        return await SendRawAsync(request, cancel).ConfigureAwait(false);
    }

    private async Task SendNotificationAsync(string method, CancellationToken cancel)
    {
        RequireValidConfiguration();
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        using var response = await http.PostAsync("api/agents/" + Uri.EscapeDataString(agentId) + "/rpc",
            new ByteArrayContent(Encoding.UTF8.GetBytes(request.ToJsonString())), cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
    }

    private async Task<JsonObject> SendRawAsync(JsonObject request, CancellationToken cancel)
    {
        RequireValidConfiguration();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(request.ToJsonString()));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var response = await http.PostAsync("api/agents/" + Uri.EscapeDataString(agentId) + "/rpc", content, cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel))?.AsObject()
            ?? throw new IOException("SessionCore returned an invalid JSON-RPC response");
    }

    private static DesktopState ToState(Snapshot? value) => value is null
        ? new DesktopState { Backend = "core", Message = "桌面未启动" }
        : new DesktopState
        {
            Backend = "core", AgentId = value.AgentId, RemoteSessionId = value.SessionId is uint id ? checked((int)id) : null,
            Generation = value.TransportGeneration,
            Phase = value.Phase == 6 ? "ready" : "starting",
            Message = value.Phase == 6 ? "运行中" : "正在准备桌面…", ViewOnly = true
        };

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new DesktopException("core_control_unauthorized", "SessionCore 拒绝了本地控制令牌。请在“后端与系统管理”中轮换 Token 或修复服务配置。");
        var text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        var detail = text;
        try
        {
            var body = JsonNode.Parse(text)?.AsObject();
            detail = body?["detail"]?.GetValue<string>() ?? body?["error"]?.GetValue<string>() ?? text;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException) { }
        throw new DesktopException("core_control_failed", $"SessionCore 控制请求失败（{(int)response.StatusCode}）：{detail}");
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) http.Dispose();
        return ValueTask.CompletedTask;
    }

}
