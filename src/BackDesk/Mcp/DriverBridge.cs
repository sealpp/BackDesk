using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using BackDesk.Runtime;

namespace BackDesk.Mcp;

internal sealed class DriverBridge : IAsyncDisposable
{
    private readonly Process _process;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly ConcurrentDictionary<string, JsonNode> _externalIds = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<JsonObject, Task>? _forward;
    private readonly Task _reader;
    private long _sequence;
    private Task? _dispose;
    private readonly object _disposeGate = new();
    internal string Generation { get; }
    internal bool Alive => !_reader.IsCompleted && _dispose is null;

    private DriverBridge(Process process, string generation, Func<JsonObject, Task>? forward)
    {
        _process = process;
        Generation = generation;
        _forward = forward;
        _reader = ReadAsync();
        _ = DrainErrorsAsync();
    }

    internal static async Task<DriverBridge> ConnectAsync(DesktopState state, Func<JsonObject, Task>? forward, CancellationToken cancel)
    {
        if (!state.Ready || state.ChildSessionId is not uint child) throw new DesktopException("desktop_not_ready", "The desktop is not ready.");
        await DriverDeployment.VerifyAsync(cancel);
        if (await Native.ProbeWorkerAsync(child, DriverDeployment.Executable, cancel) is null)
            throw new DesktopException("worker_unavailable", "The verified child worker is unavailable.");
        var info = TaskLauncher.ProcessInfo(DriverDeployment.Executable, "mcp", "--socket", Paths.WorkerSocket, "--embedded");
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardInputEncoding = info.StandardOutputEncoding = info.StandardErrorEncoding = new UTF8Encoding(false);
        var process = Process.Start(info) ?? throw new IOException("Cannot start the Cua transport.");
        var bridge = new DriverBridge(process, state.Generation, forward);
        try
        {
            var initialized = await bridge.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "BackDesk", ["version"] = BuildInfo.Version }
            }, cancel).WaitAsync(TimeSpan.FromSeconds(15), cancel);
            if (initialized["result"] is not JsonObject)
                throw new DesktopException("driver_protocol_error", "Cua initialization failed.");
            await bridge.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, cancel);
            return bridge;
        }
        catch { await bridge.DisposeAsync(); throw; }
    }

    internal Task<JsonObject> CallAsync(string name, JsonObject args, CancellationToken cancel) =>
        RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args.DeepClone() }, cancel);

    private async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken cancel)
    {
        string id = "bd-" + Interlocked.Increment(ref _sequence);
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, cancel);
            try { return await completion.Task.WaitAsync(TimeSpan.FromSeconds(120), cancel); }
            catch (OperationCanceledException)
            {
                await SendCancellationAsync(id);
                throw;
            }
            catch (TimeoutException)
            {
                await SendCancellationAsync(id);
                throw;
            }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task SendCancellationAsync(string id)
    {
        try { await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = id } }, _lifetime.Token); }
        catch (Exception error) { Log.Error("Cua cancellation transport", error); }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync(_lifetime.Token) is { } line)
            {
                JsonObject message;
                try { message = JsonNode.Parse(line) as JsonObject ?? throw new System.Text.Json.JsonException(); }
                catch (System.Text.Json.JsonException) { continue; }
                if (message["method"] is null && message["id"] is JsonValue id && id.TryGetValue<string>(out string? key) && _pending.TryGetValue(key, out var pending))
                    pending.TrySetResult(message);
                else if (message["method"] is not null && _forward is not null)
                {
                    if (message["id"] is JsonNode original)
                    {
                        string outer = "backdesk-cua-" + Guid.NewGuid().ToString("N");
                        _externalIds[outer] = original.DeepClone();
                        message["id"] = outer;
                    }
                    await _forward(message);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            foreach (var waiter in _pending.Values) waiter.TrySetException(new IOException("Cua transport closed; a pending action may have run."));
        }
    }

    internal async Task<bool> ForwardResponseAsync(JsonObject response, CancellationToken cancel)
    {
        if (response["id"] is not JsonValue value || !value.TryGetValue<string>(out var key) || !_externalIds.TryRemove(key, out var original)) return false;
        var copy = response.DeepClone().AsObject();
        copy["id"] = original;
        await SendAsync(copy, cancel);
        return true;
    }

    private async Task SendAsync(JsonObject message, CancellationToken cancel)
    {
        if (_dispose is not null) throw new IOException("Cua transport is closed.");
        await _write.WaitAsync(cancel);
        try { await _process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), cancel); await _process.StandardInput.FlushAsync(cancel); }
        finally { _write.Release(); }
    }

    private async Task DrainErrorsAsync()
    {
        try { while (await _process.StandardError.ReadLineAsync(_lifetime.Token) is not null) { } }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new ValueTask(_dispose ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            _process.StandardInput.Close();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) { try { if (!_process.HasExited) _process.Kill(); } catch (InvalidOperationException) { } }
        catch (IOException) { }
        finally
        {
            _lifetime.Cancel();
            try { await _reader; } catch (OperationCanceledException) { }
            _process.Dispose();
            _lifetime.Dispose();
        }
    }
}
