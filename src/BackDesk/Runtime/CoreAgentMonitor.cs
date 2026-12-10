namespace BackDesk.Runtime;

/// <summary>
/// Polls the SessionCore control plane for the full agent list and captures
/// per-agent thumbnails through the in-session tool channel. The monitor is the
/// observer-side source of truth for core mode: sessions live in the service,
/// so the GUI renders what the service reports instead of tracking its own
/// pipeline state.
/// Events fire on thread-pool threads; subscribers must marshal to the UI thread.
/// </summary>
internal sealed class CoreAgentMonitor : IDisposable
{
    internal sealed record Entry(
        string AgentId,
        string InstanceName,
        int Phase,
        uint? SessionId,
        string? Failure,
        int Width,
        int Height,
        byte[]? Thumbnail,
        DateTimeOffset ThumbnailAt);

    internal const int ThumbnailIntervalSeconds = 4;

    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, CoreAgentClient> captureClients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> thumbnails = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> thumbnailAt = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly TimeSpan pollInterval = TimeSpan.FromSeconds(2);
    private Entry[] entries = [];
    private int captureCursor;
    private int disposed;
    private readonly List<string> recents = [];
    private readonly string recentsFile;
    private const int MaxRecents = 8;

    internal event Action? Changed;

    internal bool ServiceReachable { get; private set; }
    internal string? ServiceError { get; private set; }

    internal CoreAgentMonitor()
    {
        recentsFile = Path.Combine(Paths.StateDirectory, "core-recents.json");
        try
        {
            if (File.Exists(recentsFile))
            {
                var stored = System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(recentsFile), Paths.Json);
                if (stored is not null) recents.AddRange(stored.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Take(MaxRecents));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        var own = CoreAgentClient.EffectiveAgentId();
        if (!recents.Contains(own, StringComparer.Ordinal)) recents.Insert(0, own);
    }

    private void RememberLive(CoreAgentClient.Snapshot[] snapshots)
    {
        var changed = false;
        foreach (var snapshot in snapshots)
        {
            if (recents.Remove(snapshot.AgentId)) changed = true;
            recents.Insert(0, snapshot.AgentId);
            changed = true;
        }
        if (recents.Count > MaxRecents) { recents.RemoveRange(MaxRecents, recents.Count - MaxRecents); changed = true; }
        if (!changed) return;
        try { File.WriteAllText(recentsFile, System.Text.Json.JsonSerializer.Serialize(recents.ToArray(), Paths.Json)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal void Start()
    {
        _ = RunAsync(lifetime.Token);
    }

    internal Entry[] Snapshot()
    {
        lock (gate) return entries;
    }

    private void Publish(Entry[] value)
    {
        lock (gate) entries = value;
        try { Changed?.Invoke(); }
        catch (Exception error) { Log.Error("agent monitor subscriber", error); }
    }

    private async Task RunAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                var snapshots = await CoreAgentClient.ListAsync(cancel).ConfigureAwait(false);
                ServiceReachable = true;
                ServiceError = null;
                PruneCaptures(snapshots);
                await CaptureRoundAsync(snapshots, cancel).ConfigureAwait(false);
                RememberLive(snapshots);
                Publish(MergeRecents(snapshots));
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
            catch (Exception error) when (error is HttpRequestException or IOException or DesktopException or System.Net.Sockets.SocketException)
            {
                ServiceReachable = false;
                ServiceError = error.Message;
                Publish([]);
            }
            catch (Exception error)
            {
                Log.Error("agent monitor poll", error);
            }
            try { await Task.Delay(pollInterval, cancel).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private Entry[] MergeRecents(CoreAgentClient.Snapshot[] snapshots)
    {
        var live = snapshots.Select(Project).ToList();
        var present = new HashSet<string>(snapshots.Select(value => value.AgentId), StringComparer.Ordinal);
        List<string> missing;
        lock (gate) missing = recents.Where(id => !present.Contains(id)).ToList();
        foreach (var id in missing)
            live.Add(new Entry(id, "", -1, null, null, 0, 0, null, DateTimeOffset.MinValue));
        return live.ToArray();
    }

    private Entry Project(CoreAgentClient.Snapshot snapshot)
    {
        byte[]? thumb;
        DateTimeOffset at;
        lock (gate)
        {
            thumbnails.TryGetValue(snapshot.AgentId, out thumb);
            thumbnailAt.TryGetValue(snapshot.AgentId, out at);
        }
        return new Entry(snapshot.AgentId, snapshot.InstanceName, snapshot.Phase, snapshot.SessionId,
            snapshot.Failure, snapshot.Width, snapshot.Height, thumb, at);
    }

    private void PruneCaptures(CoreAgentClient.Snapshot[] snapshots)
    {
        var live = new HashSet<string>(snapshots.Select(value => value.AgentId), StringComparer.Ordinal);
        List<string>? stale = null;
        lock (gate)
        {
            foreach (var id in captureClients.Keys)
                if (!live.Contains(id)) (stale ??= []).Add(id);
            foreach (var id in thumbnails.Keys)
                if (!live.Contains(id)) { thumbnails.Remove(id); thumbnailAt.Remove(id); }
        }
        if (stale is null) return;
        foreach (var id in stale)
        {
            if (!captureClients.Remove(id, out var client)) continue;
            _ = client.DisposeAsync();
        }
    }

    /// <summary>
    /// Captures at most one agent per poll cycle, round-robin across running agents,
    /// so a full-screen GDI capture never runs concurrently in several sessions and
    /// each running agent refreshes roughly every poll * agentCount seconds.
    /// </summary>
    private async Task CaptureRoundAsync(CoreAgentClient.Snapshot[] snapshots, CancellationToken cancel)
    {
        if (!CapturesEnabled) return;
        var running = snapshots.Where(value => value.Phase == 6).Select(value => value.AgentId).ToArray();
        if (running.Length == 0) return;
        for (var attempt = 0; attempt < running.Length; attempt++)
        {
            var id = running[(captureCursor + attempt) % running.Length];
            var stale = true;
            lock (gate) stale = !thumbnailAt.TryGetValue(id, out var at) || DateTimeOffset.UtcNow - at > TimeSpan.FromSeconds(ThumbnailIntervalSeconds);
            if (!stale) continue;
            captureCursor = running.Length == 0 ? 0 : (captureCursor + attempt + 1) % running.Length;
            try
            {
                if (!captureClients.TryGetValue(id, out var client))
                {
                    client = CoreAgentClient.TryCreate(id);
                    if (client is null) return;
                    captureClients[id] = client;
                }
                var png = await client.CaptureAsync(cancel).ConfigureAwait(false);
                if (png is null) return;
                lock (gate)
                {
                    thumbnails[id] = png;
                    thumbnailAt[id] = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception error) when (error is HttpRequestException or IOException or DesktopException or InvalidOperationException)
            {
                Log.Error("agent thumbnail capture " + id, error);
            }
            return;
        }
    }

    internal bool CapturesEnabled { get; set; } = true;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        lifetime.Dispose();
        foreach (var client in captureClients.Values) _ = client.DisposeAsync();
        captureClients.Clear();
    }
}
