using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace BackDesk.Runtime.SessionCore;

internal sealed class SessionCorePipeTransport : IAsyncDisposable
{
    private readonly NamedPipeClientStream pipe;
    private readonly SemaphoreSlim calls = new(1, 1);
    private int disposed;

    private SessionCorePipeTransport(NamedPipeClientStream pipe, string generation, uint serverProcessId, uint serverSessionId)
    {
        this.pipe = pipe;
        Generation = generation;
        ServerProcessId = serverProcessId;
        ServerSessionId = serverSessionId;
    }

    internal string Generation { get; }
    internal uint ServerProcessId { get; }
    internal uint ServerSessionId { get; }

    internal static async Task<SessionCorePipeTransport> ConnectAsync(string pipeName, string generation,
        uint expectedSessionId, TimeSpan timeout, CancellationToken cancel)
    {
        SessionCoreIpc.ValidatePipeName(pipeName);
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            deadline.CancelAfter(timeout);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId) ||
                !GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var sessionId))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not identify the SessionCore proxy server.");
            if (sessionId != expectedSessionId)
                throw new InvalidOperationException("The SessionCore proxy pipe belongs to the wrong Windows session.");
            return new SessionCorePipeTransport(pipe, generation, processId, sessionId);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    internal async Task<ReadOnlyMemory<byte>> SendAsync(ReadOnlyMemory<byte> request, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await calls.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            await SessionCoreIpc.WriteFrameAsync(pipe, request, cancel).ConfigureAwait(false);
            return await SessionCoreIpc.ReadFrameAsync(pipe, cancel).ConfigureAwait(false);
        }
        finally { calls.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            pipe.Dispose();
            calls.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerSessionId(SafeHandle pipe, out uint sessionId);
}
