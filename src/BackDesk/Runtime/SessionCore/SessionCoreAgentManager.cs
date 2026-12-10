
using System.Diagnostics;
using System.Text.Json;

namespace BackDesk.Runtime.SessionCore;

internal sealed record SessionCoreAgentSnapshot
{
    public required string AgentId { get; init; }
    public required string InstanceName { get; init; }
    public required Guid Attempt { get; init; }
    public string TransportGeneration { get; init; } = "";
    public uint? SessionId { get; init; }
    public required int Phase { get; init; }
    public string? Failure { get; init; }
    public string UserName { get; init; } = "";
    public string Domain { get; init; } = "";
    public string Password { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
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
                agent = ManagedAgent.Start(agentId, instance, stateDirectory, installDirectory);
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
        foreach (var path in new[] { CuaExecutable, ServiceExecutable })
            if (!File.Exists(path)) throw new FileNotFoundException("The SessionCore runtime is incomplete: " + path, path);
    }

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
        private readonly string stateDirectory;
        private readonly string installDirectory;
        private readonly string pipeName;
        private readonly string generation;
        private readonly string password;
        private readonly long startedFileTime;
        private readonly CancellationTokenSource monitorStop = new();
        private readonly Task monitor;
        private volatile int phase = SessionCoreAgentPhases.WaitingForSession;
        private volatile string? failure;
        private uint sessionId;
        private long logonFileTime;
        private SessionCoreOwnedProcess? proxy;
        private SessionCorePipeTransport? transport;
        private Process? keepalive;
        private DateTimeOffset disconnectedSince = DateTimeOffset.MaxValue;
        private int disposed;

        private ManagedAgent(string agentId, SessionCoreInstanceConfiguration instance,
            string stateDirectory, string installDirectory, string password, long startedFileTime)
        {
            AgentId = agentId;
            Instance = instance;
            this.stateDirectory = stateDirectory;
            this.installDirectory = installDirectory;
            this.password = password;
            this.startedFileTime = startedFileTime;
            pipeName = "BackDeskSessionCore." + Guid.NewGuid().ToString("N");
            generation = Guid.NewGuid().ToString("N");
            monitor = Task.Run(MonitorAsync);
        }

        internal string AgentId { get; }
        internal SessionCoreInstanceConfiguration Instance { get; }
        internal Guid Attempt { get; } = Guid.NewGuid();

        internal static ManagedAgent Start(string agentId, SessionCoreInstanceConfiguration instance,
            string stateDirectory, string installDirectory)
        {
            SessionCoreManagedUserHardening.Apply(instance, stateDirectory);
            var password = SessionCoreCredentialStore.Read(stateDirectory, instance.Name);
            var startedFileTime = DateTimeOffset.UtcNow.ToFileTime();
            return new ManagedAgent(agentId, instance, stateDirectory, installDirectory, password, startedFileTime);
        }

        internal SessionCoreAgentSnapshot Snapshot() => new()
        {
            AgentId = AgentId,
            InstanceName = Instance.Name,
            Attempt = Attempt,
            TransportGeneration = transport?.Generation ?? generation,
            SessionId = sessionId == 0 ? null : sessionId,
            Phase = phase,
            Failure = failure,
            UserName = Instance.CredentialUserName(),
            Domain = "",
            Password = password,
            Width = Instance.Width,
            Height = Instance.Height
        };

        internal Task<ReadOnlyMemory<byte>> SendAsync(ReadOnlyMemory<byte> request, CancellationToken cancel)
        {
            if (phase != SessionCoreAgentPhases.Running || transport is null)
                throw new InvalidOperationException("The SessionCore desktop is not running.");
            return transport.SendAsync(request, cancel);
        }

        private async Task MonitorAsync()
        {
            try
            {
                await BootstrapAsync(monitorStop.Token).ConfigureAwait(false);
                await WatchdogAsync(monitorStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (monitorStop.IsCancellationRequested) { }
            catch (Exception error)
            {
                phase = SessionCoreAgentPhases.Faulted;
                failure = error.Message;
            }
        }

        private async Task BootstrapAsync(CancellationToken cancel)
        {
            // The service owns session ignition: waiting for a viewer to connect first left
            // every non-GUI start path (CLI, MCP) stuck in waiting-for-session forever, since
            // nothing else is responsible for creating the session. Ignite immediately through
            // the same connection that later serves as the rendering keepalive; a viewer that
            // connects afterwards simply displaces it through same-account arbitration.
            StartKeepalive();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
            var consoleId = SessionCoreWindowsSessions.ConsoleSessionId;
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancel.ThrowIfCancellationRequested();
                var candidate = FindOwnedSession(consoleId);
                if (candidate is not null && candidate.State == SessionCoreWtsState.Active)
                {
                    phase = SessionCoreAgentPhases.StartingWorkers;
                    var serviceExecutable = Path.Combine(installDirectory, "BackDesk.exe");
                    var cuaExecutable = Path.Combine(installDirectory, "driver", "cua-driver.exe");
                    proxy = SessionCoreProcessLauncher.StartInSession(serviceExecutable,
                        ["core-agent-proxy", candidate.Id.ToString(), pipeName, generation, cuaExecutable, "mcp"],
                        installDirectory, candidate.Id);
                    transport = await SessionCorePipeTransport.ConnectAsync(pipeName, generation, candidate.Id,
                        TimeSpan.FromSeconds(20), cancel).ConfigureAwait(false);
                    sessionId = candidate.Id;
                    logonFileTime = candidate.LogonFileTime;
                    phase = SessionCoreAgentPhases.Running;
                    return;
                }
                await Task.Delay(250, cancel).ConfigureAwait(false);
            }
            throw new TimeoutException("The SessionCore Windows session did not appear. Ignition and viewer connection both failed to create it.");
        }

        private SessionCoreWtsSession? FindOwnedSession(uint consoleId)
        {
            var candidates = SessionCoreWindowsSessions.Read().Where(session =>
                session.IsOrdinaryRdp(consoleId) &&
                SessionCoreSessionIdentity.AccountMatches(Instance, session) &&
                session.LogonFileTime > 0 && session.LogonFileTime >= startedFileTime - 20_000_000).ToArray();
            if (candidates.Length > 1) throw new InvalidOperationException("The SessionCore managed account owns multiple Windows sessions.");
            return candidates.Length == 1 ? candidates[0] : null;
        }

        private async Task WatchdogAsync(CancellationToken cancel)
        {
            while (!cancel.IsCancellationRequested)
            {
                await Task.Delay(500, cancel).ConfigureAwait(false);
                if (proxy is not null && proxy.HasExited) throw new IOException("The target-session proxy exited.");
                var current = SessionCoreWindowsSessions.Read().SingleOrDefault(value => value.Id == sessionId);
                if (current is null || current.LogonFileTime != logonFileTime ||
                    !SessionCoreSessionIdentity.AccountMatches(Instance, current))
                    throw new IOException("The owned Windows session ended or changed identity.");
                UpdateKeepalive(current);
            }
        }

        private void UpdateKeepalive(SessionCoreWtsSession current)
        {
            if (current.State != SessionCoreWtsState.Disconnected)
            {
                disconnectedSince = DateTimeOffset.MaxValue;
                return;
            }
            if (disconnectedSince == DateTimeOffset.MaxValue) disconnectedSince = DateTimeOffset.UtcNow;
            if (DateTimeOffset.UtcNow - disconnectedSince < TimeSpan.FromSeconds(8)) return;
            if (keepalive is not null && !keepalive.HasExited) return;
            StartKeepalive();
        }

        private void StartKeepalive()
        {
            try
            {
                var executable = Path.Combine(installDirectory, "backdesk-rdp-session.exe");
                if (!File.Exists(executable)) return;
                var start = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = installDirectory,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    CreateNoWindow = true
                };
                start.ArgumentList.Add("--server");
                start.ArgumentList.Add("127.0.0.1");
                start.ArgumentList.Add("--port");
                start.ArgumentList.Add(ReadRdpPort().ToString());
                start.ArgumentList.Add("--client-name");
                start.ArgumentList.Add("backdesk-keepalive");
                start.ArgumentList.Add("--keyboard-layout");
                start.ArgumentList.Add(Instance.KeyboardLayout.ToString());
                start.ArgumentList.Add("--width");
                start.ArgumentList.Add(Instance.Width.ToString());
                start.ArgumentList.Add("--height");
                start.ArgumentList.Add(Instance.Height.ToString());
                var process = Process.Start(start);
                if (process is null) return;
                try
                {
                    var credentials = "{\"username\":" + JsonSerializer.Serialize(Instance.CredentialUserName()) +
                        ",\"password\":" + JsonSerializer.Serialize(password) + "}";
                    process.StandardInput.Write(credentials);
                    process.StandardInput.Dispose();
                }
                catch { }
                keepalive = process;
            }
            catch { }
        }

        private static int ReadRdpPort()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
                if (key?.GetValue("PortNumber") is int port && port > 0 && port <= 65535) return port;
            }
            catch { }
            return 3389;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            phase = SessionCoreAgentPhases.Stopping;
            monitorStop.Cancel();
            try { await monitor.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
            if (proxy is not null)
            {
                proxy.KillTree();
                await proxy.WaitForExitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                proxy.Dispose();
            }
            if (keepalive is not null)
            {
                try { if (!keepalive.HasExited) keepalive.Kill(); } catch { }
                keepalive.Dispose();
            }
            CleanupSession();
            monitorStop.Dispose();
        }

        private void CleanupSession()
        {
            if (sessionId == 0) return;
            try
            {
                var current = SessionCoreWindowsSessions.Read().SingleOrDefault(value => value.Id == sessionId);
                if (current is not null && current.LogonFileTime == logonFileTime &&
                    SessionCoreSessionIdentity.AccountMatches(Instance, current))
                    SessionCoreWindowsSessions.Logoff(current.Id);
            }
            catch { }
        }
    }
}
