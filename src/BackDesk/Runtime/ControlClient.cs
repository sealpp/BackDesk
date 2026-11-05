using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BackDesk.Runtime;

internal interface IDesktopClient
{
    Task<DesktopState> StatusAsync(CancellationToken cancel);
    Task<DesktopState> StartAsync(CancellationToken cancel);
    Task<DesktopState> StopAsync(CancellationToken cancel);
    Task<DesktopState> ShowAsync(CancellationToken cancel);
    Task<IAsyncDisposable> HoldOperationAsync(CancellationToken cancel);
}

internal sealed class ControlClient : IDesktopClient
{
    internal static async Task<NamedPipeClientStream?> ConnectAsync(int timeout, CancellationToken cancel)
    {
        var pipe = new NamedPipeClientStream(".", Paths.ControlPipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(timeout, cancel); return pipe; }
        catch (TimeoutException) { pipe.Dispose(); return null; }
        catch (IOException) { pipe.Dispose(); return null; }
    }

    internal static async Task<JsonObject?> RequestAsync(string command, int connectTimeout = 150, CancellationToken cancel = default)
    {
        await using var pipe = await ConnectAsync(connectTimeout, cancel);
        if (pipe is null) return null;
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync(new JsonObject { ["command"] = command }.ToJsonString().AsMemory(), cancel);
        string? line = await reader.ReadLineAsync(cancel);
        if (line is null) throw new IOException("The desktop host closed its control connection.");
        var response = JsonNode.Parse(line)!.AsObject();
        if (response["error"] is JsonObject error)
            throw new DesktopException(error["code"]!.GetValue<string>(), error["message"]!.GetValue<string>());
        return response;
    }

    public async Task<DesktopState> StatusAsync(CancellationToken cancel)
    {
        var result = await RequestAsync("status", cancel: cancel);
        if (result is not null) return result["state"]!.Deserialize<DesktopState>(Paths.Json)!;
        var previous = Paths.Read<DesktopState>(Paths.StateFile);
        var owned = Paths.Read<EnvironmentRecord>(Paths.EnvironmentFile);
        if (owned is not null && Native.ChildId() == owned.ChildSessionId)
            return new DesktopState { Phase = "detached", Message = "桌面已保留，可重新连接", ChildSessionId = owned.ChildSessionId, Generation = owned.Generation, InputMethod = owned.InputMethod };
        return new DesktopState { RequiresExplicitStart = previous?.RequiresExplicitStart ?? false };
    }

    internal static async Task EnsureHostAsync(CancellationToken cancel)
    {
        if (await RequestAsync("status", cancel: cancel) is not null) return;
        await Task.Run(() =>
        {
            using var gate = new Mutex(false, Paths.BootstrapMutex);
            bool owned = false;
            string? task = null;
            try
            {
                try { owned = gate.WaitOne(TimeSpan.FromSeconds(20)); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned) throw new TimeoutException("The desktop host is still starting.");
                cancel.ThrowIfCancellationRequested();
                if (RequestAsync("status", cancel: cancel).GetAwaiter().GetResult() is not null) return;
                task = TaskLauncher.Run(Paths.Executable, ["host", "--channel", Paths.Channel], Paths.ParentSessionId, "host");
                var timer = Stopwatch.StartNew();
                while (timer.Elapsed < TimeSpan.FromSeconds(20))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (RequestAsync("status", 200, cancel).GetAwaiter().GetResult() is not null) return;
                    Thread.Sleep(100);
                }
                throw new TimeoutException("The desktop host did not start.");
            }
            finally
            {
                TaskLauncher.Remove(task);
                if (owned) gate.ReleaseMutex();
            }
        }, cancel);
    }

    public async Task<DesktopState> StartAsync(CancellationToken cancel)
    {
        await EnsureHostAsync(cancel);
        return (await RequestAsync("start", 1000, cancel))!["state"]!.Deserialize<DesktopState>(Paths.Json)!;
    }

    public async Task<DesktopState> StopAsync(CancellationToken cancel)
    {
        if (await RequestAsync("status", cancel: cancel) is null)
        {
            var owned = Paths.Read<EnvironmentRecord>(Paths.EnvironmentFile);
            if (owned is null || Native.ChildId() != owned.ChildSessionId)
            {
                var stopped = new DesktopState { Message = "桌面已结束", RequiresExplicitStart = true };
                Paths.Save(Paths.StateFile, stopped);
                return stopped;
            }
            await EnsureHostAsync(cancel);
        }
        return (await RequestAsync("stop", 1000, cancel))!["state"]!.Deserialize<DesktopState>(Paths.Json)!;
    }

    public async Task<DesktopState> ShowAsync(CancellationToken cancel)
    {
        await EnsureHostAsync(cancel);
        return (await RequestAsync("show", 1000, cancel))!["state"]!.Deserialize<DesktopState>(Paths.Json)!;
    }

    public async Task<IAsyncDisposable> HoldOperationAsync(CancellationToken cancel)
    {
        var pipe = await ConnectAsync(1000, cancel) ?? throw new IOException("Desktop host is not available.");
        try
        {
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync("{\"command\":\"hold\"}".AsMemory(), cancel);
            var response = JsonNode.Parse(await reader.ReadLineAsync(cancel) ?? throw new IOException("Desktop host disconnected."))!;
            if (response["error"] is JsonObject error)
                throw new DesktopException(error["code"]!.GetValue<string>(), error["message"]!.GetValue<string>());
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }
}
