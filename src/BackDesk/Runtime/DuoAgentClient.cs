using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace BackDesk.Runtime;

/// <summary>
/// Optional client for the reconstructed SYSTEM session broker. It is enabled
/// only when BACKDESK_DUO_ENDPOINT points at a loopback DuoCore control API;
/// otherwise the existing Child Session backend remains unchanged.
/// </summary>
internal sealed class DuoAgentClient : IAsyncDisposable
{
    private sealed record Snapshot(string AgentId, string InstanceName, Guid Attempt,
        string TransportGeneration, uint? SessionId, int Phase);

    private readonly HttpClient http;
    private readonly string agentId = "backdesk-" + Guid.NewGuid().ToString("N");
    private readonly string? template;
    private readonly string? controlTokenError;
    private long requestId;
    private Snapshot? snapshot;
    private int disposed;

    private DuoAgentClient(Uri endpoint, string? template, string? controlToken, string? controlTokenError)
    {
        http = new HttpClient { BaseAddress = endpoint, Timeout = TimeSpan.FromMinutes(3) };
        if (controlToken is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", controlToken);
        this.template = template;
        this.controlTokenError = controlTokenError;
    }

    internal static DuoAgentClient? TryCreate()
    {
        var value = Environment.GetEnvironmentVariable("BACKDESK_DUO_ENDPOINT");
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https") || !IsLoopback(endpoint.Host)) return null;
        string? token = null;
        string? tokenError = null;
        try
        {
            token = Environment.GetEnvironmentVariable("BACKDESK_DUO_TOKEN")?.Trim();
            var tokenFile = Environment.GetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE");
            if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(tokenFile))
                token = File.ReadAllText(tokenFile).Trim();
            if (string.IsNullOrWhiteSpace(token)) tokenError = "Duo 后端需要 BACKDESK_DUO_TOKEN 或 BACKDESK_DUO_TOKEN_FILE。";
            else if (!ValidToken(token)) tokenError = "Duo 控制令牌必须是 64 个十六进制字符。";
        }
        catch (Exception error) { token = null; tokenError = "无法读取 Duo 控制令牌：" + error.Message; }
        return new DuoAgentClient(endpoint, Environment.GetEnvironmentVariable("BACKDESK_DUO_TEMPLATE"),
            tokenError is null ? token : null, tokenError);
    }

    private static bool ValidToken(string token) => token.Length == 64 && token.All(Uri.IsHexDigit);

    private void RequireControlToken()
    {
        if (controlTokenError is not null) throw new DesktopException("duo_control_token_missing", controlTokenError);
    }

    internal async Task<DesktopState> StatusAsync(CancellationToken cancel)
    {
        RequireControlToken();
        var response = await http.GetAsync("api/agents", cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        var values = await response.Content.ReadFromJsonAsync<Snapshot[]>(Paths.Json, cancel).ConfigureAwait(false) ?? [];
        snapshot = values.SingleOrDefault(value => string.Equals(value.AgentId, agentId, StringComparison.Ordinal));
        return ToState(snapshot);
    }

    internal async Task<DesktopState> StartAsync(CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        RequireControlToken();
        var body = template is null ? null : JsonContent.Create(new { template });
        using var response = await http.PostAsync("api/agents/" + Uri.EscapeDataString(agentId) + "/start", body, cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        snapshot = await response.Content.ReadFromJsonAsync<Snapshot>(Paths.Json, cancel).ConfigureAwait(false)
            ?? throw new IOException("DuoCore returned an empty Agent session");
        await SendAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "BackDesk", ["version"] = BuildInfo.Version }
        }, cancel).ConfigureAwait(false);
        await SendNotificationAsync("notifications/initialized", cancel).ConfigureAwait(false);
        return ToState(snapshot);
    }

    internal async Task<DesktopState> StopAsync(CancellationToken cancel)
    {
        if (snapshot is null) return new DesktopState { Backend = "duo", AgentId = agentId, Message = "桌面已结束", RequiresExplicitStart = true };
        RequireControlToken();
        using var response = await http.PostAsync("api/agents/" + Uri.EscapeDataString(agentId) + "/stop", null, cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        snapshot = null;
        return new DesktopState { Backend = "duo", AgentId = agentId, Message = "桌面已结束", RequiresExplicitStart = true };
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

    internal Task<IAsyncDisposable> HoldOperationAsync(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        return Task.FromResult<IAsyncDisposable>(NoopLease.Instance);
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
        RequireControlToken();
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        using var response = await http.PostAsync("api/agents/" + Uri.EscapeDataString(agentId) + "/rpc",
            new ByteArrayContent(Encoding.UTF8.GetBytes(request.ToJsonString())), cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
    }

    private async Task<JsonObject> SendRawAsync(JsonObject request, CancellationToken cancel)
    {
        RequireControlToken();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(request.ToJsonString()));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var response = await http.PostAsync("api/agents/" + Uri.EscapeDataString(agentId) + "/rpc", content, cancel).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancel).ConfigureAwait(false);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel))?.AsObject()
            ?? throw new IOException("DuoCore returned an invalid JSON-RPC response");
    }

    private static DesktopState ToState(Snapshot? value) => value is null
        ? new DesktopState { Backend = "duo", Message = "桌面未启动" }
        : new DesktopState
        {
            Backend = "duo", AgentId = value.AgentId, RemoteSessionId = value.SessionId is uint id ? checked((int)id) : null,
            Generation = value.TransportGeneration, Phase = value.Phase == 6 ? "ready" : "starting",
            Message = value.Phase == 6 ? "运行中" : "正在准备桌面…", ViewOnly = true
        };

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new DesktopException("duo_control_unauthorized", "DuoCore 拒绝了本地控制令牌。请更新 Duo 后端令牌配置。");
        var text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        throw new DesktopException("duo_control_failed", $"DuoCore control request failed ({(int)response.StatusCode}): {text}");
    }

    private static bool IsLoopback(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { if (snapshot is not null) await StopAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception error) { Log.Error("Duo Agent cleanup", error); }
        http.Dispose();
    }

    private sealed class NoopLease : IAsyncDisposable
    {
        internal static readonly NoopLease Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
