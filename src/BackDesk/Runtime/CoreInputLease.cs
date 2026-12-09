using System.Security.Cryptography;
using System.Text;

namespace BackDesk.Runtime;

/// <summary>
/// Cross-process input arbitration for a shared Core desktop. A Win32 mutex is
/// used because ownership is released if the owning process exits unexpectedly.
/// The mutex is acquired and released on one dedicated thread because Win32 mutex
/// ownership is thread-affine.
/// </summary>
internal sealed class CoreInputLease : IAsyncDisposable, IDisposable
{
    private readonly ManualResetEventSlim started = new();
    private readonly ManualResetEventSlim releaseRequested = new();
    private readonly ManualResetEventSlim finished = new();
    private readonly Thread worker;
    private Mutex? mutex;
    private bool acquired;
    private int disposeStarted;

    private CoreInputLease(string agentId)
    {
        worker = new Thread(() => Run(Name(agentId))) { IsBackground = true, Name = "BackDesk Core input lease" };
    }

    internal static CoreInputLease? TryAcquire(string agentId)
    {
        var lease = new CoreInputLease(agentId);
        lease.worker.Start();
        lease.started.Wait();
        if (!lease.acquired)
        {
            lease.worker.Join(1000);
            lease.DisposeEvents();
            return null;
        }
        return lease;
    }

    private void Run(string name)
    {
        try
        {
            mutex = new Mutex(false, name);
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                mutex.Dispose();
                mutex = null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ApplicationException)
        {
            acquired = false;
            try { mutex?.Dispose(); } catch { }
            mutex = null;
        }
        finally { started.Set(); }

        if (!acquired)
        {
            finished.Set();
            return;
        }

        releaseRequested.Wait();
        try
        {
            try { mutex?.ReleaseMutex(); } catch (ApplicationException) { }
            mutex?.Dispose();
            mutex = null;
        }
        finally { finished.Set(); }
    }

    private void DisposeEvents()
    {
        started.Dispose();
        releaseRequested.Dispose();
        finished.Dispose();
    }

    private static string Name(string agentId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(agentId))).ToLowerInvariant();
        return "BackDesk.Core.Input." + hash;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0) return;
        releaseRequested.Set();
        finished.Wait(TimeSpan.FromSeconds(2));
        DisposeEvents();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
