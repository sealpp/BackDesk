using System.Net;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;

namespace BackDesk.Runtime.SessionCore;

internal static class SessionCoreServiceEntry
{
    internal static void Run()
    {
        ServiceBase.Run(new SessionCoreWindowsService());
    }
}

internal sealed class SessionCoreWindowsService : ServiceBase
{
    private SessionCoreControlServer? server;

    internal SessionCoreWindowsService()
    {
        ServiceName = SessionCoreLayout.ServiceName;
        CanStop = true;
        CanPauseAndContinue = false;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        server = new SessionCoreControlServer(SessionCoreLayout.ServiceSettingsFile);
        server.Start();
    }

    protected override void OnStop()
    {
        server?.Dispose();
        server = null;
    }
}

internal sealed record SessionCoreTokenState
{
    public required string CurrentSha256 { get; init; }
    public string? PreviousSha256 { get; init; }
    public string? PreviousExpiresAt { get; init; }
}

internal sealed class SessionCoreControlServer : IDisposable
{
    private readonly string settingsPath;
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly object rotationGate = new();
    private readonly SessionCoreAgentManager agents;
    private Task? loop;
    private SessionCoreServiceSettings settings;
    private string currentHash;
    private string? previousHash;
    private DateTimeOffset previousExpires;

    internal SessionCoreControlServer(string settingsPath)
    {
        this.settingsPath = settingsPath;
        settings = LoadSettings(settingsPath);
        agents = new SessionCoreAgentManager(settings.StateDirectory, settings.InstallDirectory);
        currentHash = settings.ControlTokenSha256;
        LoadTokenState();
    }

    internal void Start()
    {
        listener.Prefixes.Add($"http://{settings.ControlAddress}:{settings.ControlPort}/");
        listener.Start();
        loop = Task.Run(ReceiveLoop);
    }

    public void Dispose()
    {
        stopped.Cancel();
        try { listener.Stop(); } catch { }
        try { loop?.Wait(TimeSpan.FromSeconds(3)); } catch { }
        listener.Close();
        try { agents.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10)); } catch { }
        stopped.Dispose();
    }

    private async Task ReceiveLoop()
    {
        while (!stopped.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (HttpListenerException) when (stopped.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            if (!IsAuthorized(context.Request))
            {
                await WriteJsonAsync(context, HttpStatusCode.Unauthorized, new { error = "unauthorized" }).ConfigureAwait(false);
                return;
            }

            var path = context.Request.Url?.AbsolutePath.Trim('/') ?? string.Empty;
            if (context.Request.HttpMethod == "GET" && path == "api/status")
            {
                await WriteJsonAsync(context, HttpStatusCode.OK, StatusPayload()).ConfigureAwait(false);
                return;
            }

            if (context.Request.HttpMethod == "GET" && path == "api/agents")
            {
                await WriteJsonAsync(context, HttpStatusCode.OK, agents.Read()).ConfigureAwait(false);
                return;
            }

            if (path == "api/startup-items")
            {
                if (context.Request.HttpMethod == "GET")
                {
                    await WriteJsonAsync(context, HttpStatusCode.OK, SessionCoreManagedUserHardening.Inspect(settings.StateDirectory)).ConfigureAwait(false);
                    return;
                }
                if (context.Request.HttpMethod == "POST")
                {
                    var configuration = await JsonSerializer.DeserializeAsync<SessionCoreStartupConfiguration>(context.Request.InputStream, Paths.Json, stopped.Token).ConfigureAwait(false)
                        ?? throw new InvalidDataException("Empty SessionCore startup configuration.");
                    var instances = SessionCoreHostConfiguration.Load(settings.StateDirectory).Instances;
                    var snapshot = SessionCoreManagedUserHardening.SaveAndApply(configuration, instances, settings.StateDirectory);
                    await WriteJsonAsync(context, HttpStatusCode.OK, snapshot).ConfigureAwait(false);
                    return;
                }
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 4 && segments[0] == "api" && segments[1] == "agents")
            {
                var agentId = Uri.UnescapeDataString(segments[2]);
                if (context.Request.HttpMethod == "POST" && segments[3] == "start")
                {
                    var snapshot = await agents.StartAsync(agentId, stopped.Token).ConfigureAwait(false);
                    await WriteJsonAsync(context, HttpStatusCode.OK, snapshot).ConfigureAwait(false);
                    return;
                }
                if (context.Request.HttpMethod == "POST" && segments[3] == "stop")
                {
                    await agents.StopAsync(agentId).ConfigureAwait(false);
                    await WriteJsonAsync(context, HttpStatusCode.OK, new { stopped = true }).ConfigureAwait(false);
                    return;
                }
                if (context.Request.HttpMethod == "POST" && segments[3] == "rpc")
                {
                    using var memory = new MemoryStream();
                    await context.Request.InputStream.CopyToAsync(memory).ConfigureAwait(false);
                    if (memory.Length is <= 0 or > SessionCoreIpc.MaxFrameBytes) throw new InvalidDataException("Invalid Agent RPC frame size.");
                    var response = await agents.SendAsync(agentId, memory.ToArray(), stopped.Token).ConfigureAwait(false);
                    await WriteRawJsonAsync(context, HttpStatusCode.OK, response).ConfigureAwait(false);
                    return;
                }
            }

            if (context.Request.HttpMethod == "POST" && path == "api/control/token/rotate")
            {
                var payload = RotateToken();
                await WriteJsonAsync(context, HttpStatusCode.OK, payload).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(context, HttpStatusCode.NotFound, new { error = "not_found" }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            try { await WriteJsonAsync(context, HttpStatusCode.InternalServerError, new { error = "session_core_error", detail = error.Message }).ConfigureAwait(false); }
            catch { }
        }
        finally
        {
            try { context.Response.Close(); } catch { }
        }
    }

    private object StatusPayload() => new
    {
        product = "BackDesk SessionCore",
        version = BuildInfo.Version,
        service = SessionCoreLayout.ServiceName,
        stateDirectory = settings.StateDirectory,
        installDirectory = settings.InstallDirectory,
        capabilities = new[] { "service-control-plane", "token-authentication", "token-rotation", "managed-lifecycle", "ordinary-rdp-session", "direct-embedded-viewer", "managed-startup-items" },
        pendingCapabilities = Array.Empty<string>(),
        agents = agents.Read()
    };

    private object RotateToken()
    {
        lock (rotationGate)
        {
            var token = SessionCoreTokens.NewToken();
            var newHash = SessionCoreTokens.Sha256Hex(token);
            var oldHash = currentHash;
            var expires = DateTimeOffset.UtcNow.AddMinutes(2);
            ActivateRotation(newHash, oldHash, expires);
            try
            {
                SessionCoreTokens.WriteUserTokenFile(settings.ControlTokenFile, settings.ControlTokenOwnerSid, token);
            }
            catch
            {
                ActivateRotation(oldHash, null, DateTimeOffset.MinValue);
                throw;
            }
            SaveTokenState(new SessionCoreTokenState { CurrentSha256 = newHash });
            previousHash = null;
            previousExpires = DateTimeOffset.MinValue;
            return new { rotated = true, tokenFile = settings.ControlTokenFile, previousTokenValidUntil = (string?)null };
        }
    }

    private void ActivateRotation(string newHash, string? oldHash, DateTimeOffset expires)
    {
        currentHash = newHash;
        previousHash = oldHash;
        previousExpires = expires;
        SaveTokenState(new SessionCoreTokenState
        {
            CurrentSha256 = newHash,
            PreviousSha256 = oldHash,
            PreviousExpiresAt = oldHash is null ? null : expires.ToString("O")
        });
    }

    private bool IsAuthorized(HttpListenerRequest request)
    {
        var header = request.Headers["Authorization"];
        if (header is null || !header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var token = header["Bearer ".Length..].Trim();
        if (!SessionCoreTokens.IsHexToken(token)) return false;
        var hash = SessionCoreTokens.Sha256Hex(token);
        if (FixedEquals(hash, currentHash)) return true;
        return previousHash is not null && DateTimeOffset.UtcNow < previousExpires && FixedEquals(hash, previousHash);
    }

    private static bool FixedEquals(string left, string right)
    {
        var a = Convert.FromHexString(left);
        var b = Convert.FromHexString(right);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private void LoadTokenState()
    {
        var path = TokenStatePath();
        try
        {
            var state = File.Exists(path) ? JsonSerializer.Deserialize<SessionCoreTokenState>(File.ReadAllText(path), Paths.Json) : null;
            if (state is null) return;
            if (string.Equals(state.CurrentSha256, settings.ControlTokenSha256, StringComparison.OrdinalIgnoreCase)) return;
            currentHash = state.CurrentSha256;
            previousHash = state.PreviousSha256;
            previousExpires = DateTimeOffset.TryParse(state.PreviousExpiresAt, out var expires) ? expires : DateTimeOffset.MinValue;
        }
        catch (IOException) { }
        catch (JsonException) { }
    }

    private void SaveTokenState(SessionCoreTokenState state)
    {
        var path = TokenStatePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state, Paths.Json));
        File.Move(temporary, path, true);
    }

    private string TokenStatePath() => Path.Combine(settings.StateDirectory, "control-token.json");

    private static SessionCoreServiceSettings LoadSettings(string path)
    {
        var settings = JsonSerializer.Deserialize<SessionCoreServiceSettings>(File.ReadAllText(path), Paths.Json)
            ?? throw new InvalidDataException("Missing SessionCore service settings.");
        if (!IPAddress.TryParse(settings.ControlAddress, out var address) || !IPAddress.IsLoopback(address))
            throw new InvalidDataException("SessionCore control address must be loopback.");
        if (settings.ControlPort is < 1 or > 65535) throw new InvalidDataException("SessionCore control port is invalid.");
        if (!SessionCoreTokens.IsHexToken(settings.ControlTokenSha256)) throw new InvalidDataException("SessionCore token hash must be SHA-256 hex.");
        return settings;
    }

    private static async Task WriteRawJsonAsync(HttpListenerContext context, HttpStatusCode status, ReadOnlyMemory<byte> payload)
    {
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = payload.Length;
        await context.Response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpListenerContext context, HttpStatusCode status, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Paths.Json);
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }
}
