using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace BackDesk.Runtime.SessionCore;

internal sealed record SessionCoreAgentSnapshot
{
    public required string AgentId { get; init; }
    public required string InstanceName { get; init; }
    public required Guid Attempt { get; init; }
    public string TransportGeneration { get; init; } = "";
    public uint? SessionId { get; init; }
    public int ViewerPort { get; init; }
    public string ViewerKey { get; init; } = "";
    public required int Phase { get; init; }
    public string? Failure { get; init; }
}

internal static class SessionCoreAgentPhases
{
    internal const int Starting = 2;
    internal const int WaitingForSession = 3;
    internal const int StartingWorkers = 5;
    internal const int Running = 6;
    internal const int Stopping = 10;
    internal const int Faulted = 11;
}

internal sealed class SessionCoreAgentManager : IAsyncDisposable
{
    private readonly string stateDirectory;
    private readonly string installDirectory;
    private readonly object gate = new();
    private readonly Dictionary<string, ManagedAgent> agents = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private bool disposed;

    internal SessionCoreAgentManager(string stateDirectory, string installDirectory)
    {
        this.stateDirectory = Path.GetFullPath(stateDirectory);
        this.installDirectory = Path.GetFullPath(installDirectory);
    }

    internal IReadOnlyList<SessionCoreAgentSnapshot> Read()
    {
        lock (gate) return agents.Values.Select(value => value.Snapshot()).ToArray();
    }

    internal async Task<SessionCoreAgentSnapshot> StartAsync(string agentId, CancellationToken cancel)
    {
        ValidateAgentId(agentId);
        await lifecycle.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            lock (gate)
                if (agents.ContainsKey(agentId)) throw new InvalidOperationException("The Agent already owns a SessionCore desktop: " + agentId);

            var configuration = SessionCoreHostConfiguration.Load(stateDirectory);
            var instance = SelectInstance(configuration);
            RequireRuntimeFiles();
            RequireIndependentAccount(instance);

            ManagedAgent? agent = null;
            try
            {
                agent = await ManagedAgent.StartAsync(agentId, instance, stateDirectory, installDirectory, cancel).ConfigureAwait(false);
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    agents.Add(agentId, agent);
                }
                return agent.Snapshot();
            }
            catch
            {
                if (agent is not null) await agent.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    internal async Task StopAsync(string agentId)
    {
        ManagedAgent? agent;
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate) agents.Remove(agentId, out agent);
        }
        finally { lifecycle.Release(); }
        if (agent is not null) await agent.DisposeAsync().ConfigureAwait(false);
    }

    internal async Task<ReadOnlyMemory<byte>> SendAsync(string agentId, ReadOnlyMemory<byte> request, CancellationToken cancel)
    {
        ManagedAgent? agent;
        lock (gate) agents.TryGetValue(agentId, out agent);
        if (agent is null) throw new KeyNotFoundException("The Agent has no active SessionCore desktop.");
        return await agent.SendAsync(request, cancel).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        ManagedAgent[] snapshot;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            snapshot = agents.Values.ToArray();
            agents.Clear();
        }
        foreach (var agent in snapshot) await agent.DisposeAsync().ConfigureAwait(false);
        lifecycle.Dispose();
    }

    private SessionCoreInstanceConfiguration SelectInstance(SessionCoreHostConfiguration configuration)
    {
        lock (gate)
            return configuration.Instances.FirstOrDefault(instance =>
                !agents.Values.Any(agent => string.Equals(agent.Instance.Name, instance.Name, StringComparison.OrdinalIgnoreCase)))
                ?? throw new InvalidOperationException("No free SessionCore managed account is available.");
    }

    private void RequireRuntimeFiles()
    {
        var runtimeLibraries = new[]
        {
            "libfreerdp3.dll", "libfreerdp-client3.dll", "libwinpr3.dll", "libssl-3-x64.dll", "libcrypto-3-x64.dll",
            "zlib1.dll", "libc++.dll", "libunwind.dll", "libwinpthread-1.dll"
        };
        foreach (var path in new[] { RdpExecutable, CuaExecutable, ServiceExecutable }
            .Concat(runtimeLibraries.Select(name => Path.Combine(installDirectory, name))))
            if (!File.Exists(path)) throw new FileNotFoundException("The SessionCore runtime is incomplete: " + path, path);
    }

    private string RdpExecutable => Path.Combine(installDirectory, "backdesk-rdp-session.exe");
    private string CuaExecutable => Path.Combine(installDirectory, "driver", "cua-driver.exe");
    private string ServiceExecutable => Path.Combine(installDirectory, "BackDesk.exe");

    private static void RequireIndependentAccount(SessionCoreInstanceConfiguration instance)
    {
        var occupied = SessionCoreWindowsSessions.Read().Any(session => session.Id != 0 && session.Id != 65538 &&
            session.State is SessionCoreWtsState.Active or SessionCoreWtsState.Connected or SessionCoreWtsState.Disconnected &&
            SessionCoreSessionIdentity.AccountMatches(instance, session));
        if (occupied) throw new InvalidOperationException("The SessionCore managed account already owns a Windows session: " + instance.UserName);
    }

    private static void ValidateAgentId(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId) || agentId.Length > 128 || agentId.Any(char.IsControl))
            throw new ArgumentException("Invalid Agent id.");
    }

    private sealed class ManagedAgent : IAsyncDisposable
    {
        private readonly CancellationTokenSource monitorStop = new();
        private readonly Task monitor;
        private readonly SessionCoreOwnedProcess rdp;
        private readonly SessionCoreOwnedProcess proxy;
        private readonly SessionCorePipeTransport transport;
        private readonly long logonFileTime;
        private readonly int viewerPort;
        private readonly string viewerKey;
        private volatile int phase = SessionCoreAgentPhases.Running;
        private volatile string? failure;
        private int disposed;

        private ManagedAgent(string agentId, SessionCoreInstanceConfiguration instance, uint sessionId, long logonFileTime,
            int viewerPort, string viewerKey, SessionCoreOwnedProcess rdp, SessionCoreOwnedProcess proxy, SessionCorePipeTransport transport)
        {
            this.viewerPort = viewerPort;
            this.viewerKey = viewerKey;
            AgentId = agentId;
            Instance = instance;
            SessionId = sessionId;
            this.logonFileTime = logonFileTime;
            this.rdp = rdp;
            this.proxy = proxy;
            this.transport = transport;
            monitor = Task.Run(MonitorAsync);
        }

        internal string AgentId { get; }
        internal SessionCoreInstanceConfiguration Instance { get; }
        internal uint SessionId { get; }
        internal Guid Attempt { get; } = Guid.NewGuid();

        internal static async Task<ManagedAgent> StartAsync(string agentId, SessionCoreInstanceConfiguration instance,
            string stateDirectory, string installDirectory, CancellationToken cancel)
        {
            SessionCoreManagedUserHardening.Apply(instance, stateDirectory);
            var baseline = SessionCoreWindowsSessions.Read();
            var startedFileTime = DateTimeOffset.UtcNow.ToFileTime();
            var viewerPort = ReserveLoopbackPort();
            var viewerKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var rdp = LaunchRdp(instance, stateDirectory, installDirectory, viewerPort, viewerKey);
            SessionCoreWtsSession? lease = null;
            SessionCoreOwnedProcess? proxy = null;
            SessionCorePipeTransport? transport = null;
            try
            {
                lease = await WaitForSessionAsync(instance, baseline, startedFileTime, rdp, cancel).ConfigureAwait(false);
                var pipeName = "BackDeskSessionCore." + Guid.NewGuid().ToString("N");
                var generation = Guid.NewGuid().ToString("N");
                var serviceExecutable = Path.Combine(installDirectory, "BackDesk.exe");
                var cuaExecutable = Path.Combine(installDirectory, "driver", "cua-driver.exe");
                proxy = SessionCoreProcessLauncher.StartInSession(serviceExecutable,
                    ["core-agent-proxy", lease.Id.ToString(), pipeName, generation, cuaExecutable, "mcp"],
                    installDirectory, lease.Id);
                transport = await SessionCorePipeTransport.ConnectAsync(pipeName, generation, lease.Id,
                    TimeSpan.FromSeconds(15), cancel).ConfigureAwait(false);
                return new ManagedAgent(agentId, instance, lease.Id, lease.LogonFileTime, viewerPort, viewerKey, rdp, proxy, transport);
            }
            catch
            {
                if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
                if (proxy is not null)
                {
                    proxy.KillTree();
                    await proxy.WaitForExitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    proxy.Dispose();
                }
                CleanupRdpAndSession(instance, lease, rdp);
                throw;
            }
        }

        private static SessionCoreOwnedProcess LaunchRdp(SessionCoreInstanceConfiguration instance, string stateDirectory, string installDirectory, int viewerPort, string viewerKey)
        {
            var rdpExecutable = Path.Combine(installDirectory, "backdesk-rdp-session.exe");
            var arguments = new List<string>
            {
                "--server", "127.0.0.1", "--port", ReadRdpPort().ToString(),
                "--client-name", instance.Name,
                "--keyboard-layout", instance.KeyboardLayout.ToString(),
                "--width", instance.Width.ToString(), "--height", instance.Height.ToString(),
                "--viewer-port", viewerPort.ToString(),
                "--require-independent-account"
            };
            var process = SessionCoreProcessLauncher.StartRdpClient(rdpExecutable, arguments, installDirectory);
            var password = SessionCoreCredentialStore.Read(stateDirectory, instance.Name);
            var payload = JsonSerializer.Serialize(new { username = instance.CredentialUserName(), password, viewerKey });
            try
            {
                process.Input!.Write(payload);
                process.Input.Flush();
                process.Input.Close();
            }
            catch
            {
                process.KillTree();
                process.Dispose();
                throw;
            }
            return process;
        }

        private static int ReserveLoopbackPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static int ReadRdpPort()
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
            return key?.GetValue("PortNumber", 3389) is int port and > 0 and <= 65535 ? port : 3389;
        }

        private static string RdpDiagnostics(SessionCoreOwnedProcess rdp)
        {
            static string Compact(string value)
            {
                var compact = value.Replace('\r', ' ').Replace('\n', '|').Trim();
                return compact.Length <= 1500 ? compact : compact[^1500..];
            }
            var stdout = Compact(rdp.StdoutTail);
            var stderr = Compact(rdp.StderrTail);
            if (stdout.Length == 0 && stderr.Length == 0) return "";
            return " RDP stdout: " + stdout + " RDP stderr: " + stderr;
        }

        private static async Task<SessionCoreWtsSession> WaitForSessionAsync(SessionCoreInstanceConfiguration instance,
            IReadOnlyList<SessionCoreWtsSession> baseline, long startedFileTime, SessionCoreOwnedProcess rdp, CancellationToken cancel)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancel.ThrowIfCancellationRequested();
                if (rdp.HasExited) throw new IOException("The SessionCore RDP client exited before the desktop became ready (exit code " + rdp.ExitCode + ")." + RdpDiagnostics(rdp));
                var sessions = SessionCoreWindowsSessions.Read();
                var candidates = sessions.Where(session => string.Equals(session.ClientName, instance.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (candidates.Length > 1) throw new InvalidOperationException("The SessionCore client name identifies multiple Windows sessions.");
                if (candidates.Length == 1)
                {
                    var candidate = candidates[0];
                    if (baseline.Any(previous => previous.Id == candidate.Id && previous.LogonFileTime != 0 && previous.LogonFileTime == candidate.LogonFileTime))
                        throw new InvalidOperationException("Refusing to adopt a pre-existing Windows session.");
                    if (!string.IsNullOrEmpty(candidate.UserName) && !SessionCoreSessionIdentity.AccountMatches(instance, candidate))
                        throw new InvalidOperationException("The SessionCore client name belongs to an unexpected Windows account.");
                    if (candidate.State == SessionCoreWtsState.Active)
                    {
                        SessionCoreSessionIdentity.RequireOwned(instance, candidate, startedFileTime, SessionCoreWindowsSessions.ConsoleSessionId);
                        return candidate;
                    }
                }
                await Task.Delay(250, cancel).ConfigureAwait(false);
            }
            throw new TimeoutException("The SessionCore RDP desktop did not become ready.");
        }

        internal SessionCoreAgentSnapshot Snapshot() => new()
        {
            AgentId = AgentId,
            InstanceName = Instance.Name,
            Attempt = Attempt,
            TransportGeneration = transport.Generation,
            SessionId = SessionId,
            ViewerPort = viewerPort,
            ViewerKey = viewerKey,
            Phase = phase,
            Failure = failure
        };

        internal Task<ReadOnlyMemory<byte>> SendAsync(ReadOnlyMemory<byte> request, CancellationToken cancel)
        {
            if (phase != SessionCoreAgentPhases.Running) throw new InvalidOperationException("The SessionCore desktop is not running.");
            return transport.SendAsync(request, cancel);
        }

        private async Task MonitorAsync()
        {
            while (!monitorStop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, monitorStop.Token).ConfigureAwait(false);
                    if (rdp.HasExited) throw new IOException("The RDP client exited." + RdpDiagnostics(rdp));
                    if (proxy.HasExited) throw new IOException("The target-session proxy exited.");
                    var current = SessionCoreWindowsSessions.Read().SingleOrDefault(value => value.Id == SessionId);
                    if (current is null || current.LogonFileTime != logonFileTime ||
                        !SessionCoreSessionIdentity.AccountMatches(Instance, current))
                        throw new IOException("The owned Windows session ended or changed identity.");
                }
                catch (OperationCanceledException) when (monitorStop.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    phase = SessionCoreAgentPhases.Faulted;
                    failure = error.Message;
                    return;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            phase = SessionCoreAgentPhases.Stopping;
            monitorStop.Cancel();
            try { await monitor.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            await transport.DisposeAsync().ConfigureAwait(false);
            proxy.KillTree();
            await proxy.WaitForExitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            proxy.Dispose();
            CleanupRdpAndSession(Instance, CurrentLeaseSnapshot(), rdp);
            monitorStop.Dispose();
        }

        private SessionCoreWtsSession? CurrentLeaseSnapshot() =>
            SessionCoreWindowsSessions.Read().SingleOrDefault(value => value.Id == SessionId && value.LogonFileTime == logonFileTime);

        private static void CleanupRdpAndSession(SessionCoreInstanceConfiguration instance, SessionCoreWtsSession? lease, SessionCoreOwnedProcess rdp)
        {
            if (lease is not null)
            {
                try
                {
                    var current = SessionCoreWindowsSessions.Read().SingleOrDefault(value => value.Id == lease.Id);
                    if (current is not null && current.LogonFileTime == lease.LogonFileTime &&
                        SessionCoreSessionIdentity.AccountMatches(instance, current))
                        SessionCoreWindowsSessions.Logoff(current.Id);
                }
                catch { }
            }
            rdp.KillTree();
            rdp.WaitForExitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            rdp.Dispose();
        }
    }
}
