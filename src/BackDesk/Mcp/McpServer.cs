using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BackDesk.Runtime;

namespace BackDesk.Mcp;

internal sealed class McpServer(IDesktopClient desktop, CoreAgentClient? core = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _output = new(1, 1);
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pending = new();
    private DriverBridge? _bridge;
    private TextWriter? _writer;
    private bool _initialized;
    private readonly CoreAgentClient? _core = core;

    internal async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancel = default)
    {
        _writer = output;
        var calls = new List<Task>();
        try
        {
            while (await input.ReadLineAsync(cancel) is { } line)
            {
                JsonObject request;
                try { request = JsonNode.Parse(line) as JsonObject ?? throw new JsonException(); }
                catch (JsonException)
                { await WriteAsync(Error(null, -32700, "Invalid JSON-RPC message.")); continue; }
                var id = request["id"]?.DeepClone();
                if (StringValue(request["jsonrpc"]) != "2.0" || id is not null && !ValidId(id)
                    || request["method"] is not null && StringValue(request["method"]) is null
                    || request["params"] is not null and not JsonObject)
                { await WriteAsync(Error(null, -32600, "Invalid JSON-RPC request.")); continue; }
                if (request["method"] is null)
                {
                    if (_bridge is not null) await _bridge.ForwardResponseAsync(request, cancel);
                    continue;
                }
                string method = StringValue(request["method"])!;
                var parameters = request["params"] as JsonObject ?? new JsonObject();
                if (method == "notifications/cancelled")
                {
                    string? key = parameters["requestId"]?.ToJsonString();
                    if (key is not null && _pending.TryGetValue(key, out var pending)) pending.Cancel();
                    continue;
                }
                if (id is null) continue;
                if (method == "initialize")
                {
                    _initialized = true;
                    var instructions = _core is null
                        ? "Cua tools run in a separate background Windows desktop and start it on first use. MCP initialization never starts a desktop. Use backdesk_status to inspect, backdesk_show to watch, and backdesk_stop only to sign out the entire desktop. Disconnecting preserves it. Cua lifecycle labels and element tokens belong to their transport; after reconnecting, use a fresh Cua session and observe again. After a manual stop, call backdesk_start explicitly to resume. Never replay uncertain input without observing."
                        : "Cua tools run in an ordinary RDP session owned by the SessionCore broker. MCP initialization never starts a desktop. By default the GUI and MCP connections share the backdesk-main desktop; disconnecting does not stop it. Use backdesk_status to inspect, backdesk_start explicitly after a manual stop, and backdesk_stop only when the shared desktop should end. Never replay uncertain input without observing.";
                    await WriteAsync(Result(id, new JsonObject
                    {
                        ["protocolVersion"] = StringValue(parameters["protocolVersion"]) is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25" ? parameters["protocolVersion"]!.DeepClone() : JsonValue.Create("2025-06-18"),
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "BackDesk", ["version"] = BuildInfo.Version },
                        ["instructions"] = instructions
                    }));
                }
                else if (!_initialized) await WriteAsync(Error(id, -32000, "Initialize the MCP connection first."));
                else if (method == "ping") await WriteAsync(Result(id, new JsonObject()));
                else if (method == "tools/list") await WriteAsync(Result(id, new JsonObject { ["tools"] = Catalog.Definitions() }));
                else if (method == "tools/call")
                {
                    string? name = StringValue(parameters["name"]);
                    if (name is null || parameters["arguments"] is not null and not JsonObject)
                    { await WriteAsync(Error(id, -32602, "Invalid tool arguments.")); continue; }
                    var args = parameters["arguments"] as JsonObject ?? new JsonObject();
                    if (Catalog.Validate(name, args) is { } invalid)
                    { await WriteAsync(Result(id, Text(invalid, true, "invalid_arguments"))); continue; }
                    var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    string key = id.ToJsonString();
                    if (!_pending.TryAdd(key, lifetime))
                    { lifetime.Dispose(); await WriteAsync(Error(id, -32600, "Request ID already in use.")); continue; }
                    if (name == "backdesk_stop") foreach (var (otherKey, pending) in _pending) if (otherKey != key) pending.Cancel();
                    calls.RemoveAll(t => t.IsCompleted);
                    calls.Add(ExecuteAsync(id, key, name, args, lifetime));
                }
                else await WriteAsync(Error(id, -32601, "Method not found."));
            }
        }
        finally
        {
            foreach (var pending in _pending.Values) pending.Cancel();
            await Task.WhenAll(calls);
        }
    }

    private async Task ExecuteAsync(JsonNode id, string key, string name, JsonObject args, CancellationTokenSource lifetime)
    {
        JsonObject response;
        try { response = Result(id, await CallAsync(name, args, lifetime.Token)); }
        catch (OperationCanceledException) { response = Result(id, Text("Request cancelled. Input already delivered may have executed; observe before continuing.", true, "cancelled")); }
        catch (DesktopException error) { response = Result(id, Text(error.Message, true, error.Code)); }
        catch (Exception error)
        {
            Log.Error("MCP tool failed: " + name, error);
            response = Result(id, Text("Desktop operation failed. An action may have run; inspect status and observe before retrying.", true, "operation_failed"));
        }
        finally { _pending.TryRemove(key, out _); lifetime.Dispose(); }
        try { await WriteAsync(response); } catch (IOException) { }
    }

    internal async Task<JsonObject> CallAsync(string name, JsonObject args, CancellationToken cancel)
    {
        if (Catalog.Validate(name, args) is { } invalid) return Text(invalid, true, "invalid_arguments");
        if (_core is not null) return await CallCoreAsync(name, args, cancel).ConfigureAwait(false);
        if (name == "backdesk_status") return State(await desktop.StatusAsync(cancel));
        if (name == "backdesk_start") return State(await desktop.StartAsync(cancel), requireReady: true);
        if (name == "backdesk_show") return State(await desktop.ShowAsync(cancel));
        if (name == "backdesk_stop")
        {
            var state = await desktop.StopAsync(cancel);
            var previous = Interlocked.Exchange(ref _bridge, null);
            if (previous is not null) await previous.DisposeAsync();
            return State(state);
        }
        if (!await _operation.WaitAsync(0, cancel)) return Text("Another operation is in progress. This MVP does not queue desktop work.", true, "busy");
        try
        {
            var state = await desktop.StatusAsync(cancel);
            if (!state.Ready)
            {
                if (state.RequiresExplicitStart) return Text("The desktop was stopped. Call backdesk_start explicitly before continuing.", true, "desktop_stopped");
                state = await desktop.StartAsync(cancel);
            }
            if (!state.Ready) return State(state, requireReady: true);
            if (!state.ViewOnly) return Text("The user is controlling the desktop. Hand it back before continuing.", true, "user_control");
            await using var held = await desktop.HoldOperationAsync(cancel);
            if (_bridge is null || !_bridge.Alive || _bridge.Generation != state.Generation)
            {
                if (_bridge is not null) await _bridge.DisposeAsync();
                _bridge = await DriverBridge.ConnectAsync(state, WriteAsync, cancel);
            }
            if (state.ChildSessionId is not uint child || await Native.ProbeWorkerAsync(child, DriverDeployment.Executable, cancel) is null)
                throw new DesktopException("worker_unavailable", "The verified child worker is unavailable.");
            var result = await _bridge.CallAsync(name, args, cancel);
            if (result["result"] is JsonObject toolResult) return toolResult.DeepClone().AsObject();
            return Text(result["error"]?["message"]?.GetValue<string>() ?? "Cua returned an invalid response.", true, "cua_error");
        }
        catch
        {
            var previous = Interlocked.Exchange(ref _bridge, null);
            if (previous is not null) await previous.DisposeAsync();
            throw;
        }
        finally { _operation.Release(); }
    }

    private async Task<JsonObject> CallCoreAsync(string name, JsonObject args, CancellationToken cancel)
    {
        if (name == "backdesk_status") return State(await _core!.StatusAsync(cancel));
        if (name == "backdesk_start") return State(await _core!.StartAsync(cancel), requireReady: true);
        if (name == "backdesk_show") return State(await _core!.StatusAsync(cancel));
        if (name == "backdesk_stop") return State(await _core!.StopAsync(cancel));
        var state = await _core!.StatusAsync(cancel).ConfigureAwait(false);
        if (!state.Ready)
        {
            if (state.RequiresExplicitStart) return Text("The desktop was stopped. Call backdesk_start explicitly before continuing.", true, "desktop_stopped");
            if (state.AgentId is null) state = await _core.StartAsync(cancel).ConfigureAwait(false);
        }
        if (!state.Ready) return State(state, requireReady: true);
        if (!state.ViewOnly) return Text("The user is controlling the desktop. Hand it back before continuing.", true, "user_control");
        try
        {
            await using var held = await _core.HoldOperationAsync(cancel).ConfigureAwait(false);
            return await _core.CallAsync(name, args, cancel).ConfigureAwait(false);
        }
        catch (DesktopException error) when (error.Code is "user_control" or "desktop_busy")
        {
            return Text(error.Message, true, error.Code);
        }
    }

    private static JsonObject State(DesktopState state, bool requireReady = false)
    {
        bool error = state.Phase is "error" or "needs_setup" or "needs_sign_in" || requireReady && !state.Ready;
        var result = Text(state.Message, error, state.ErrorCode);
        result["structuredContent"] = JsonSerializer.SerializeToNode(state, Paths.Json);
        return result;
    }

    private static string? StringValue(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool ValidId(JsonNode node) => node is JsonValue value && (value.TryGetValue<string>(out _) || value.TryGetValue<long>(out _));

    internal static JsonObject Text(string message, bool error = false, string? code = null) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
        ["isError"] = error,
        ["structuredContent"] = code is null ? null : new JsonObject { ["errorCode"] = code }
    };

    private static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
    private static JsonObject Error(JsonNode? id, int code, string message) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
    private async Task WriteAsync(JsonObject message)
    {
        if (_writer is null) return;
        await _output.WaitAsync();
        try { await _writer.WriteLineAsync(message.ToJsonString()); await _writer.FlushAsync(); }
        finally { _output.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_bridge is not null) await _bridge.DisposeAsync();
        if (_core is not null) await _core.DisposeAsync();
    }
}
