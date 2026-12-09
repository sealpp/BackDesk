using System.Net;
using System.Net.Sockets;
using System.Text;
using BackDesk.Runtime;

internal static class DuoClientChecks
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    internal static async Task TokenConfiguration()
    {
        using var missing = new EnvironmentScope("http://127.0.0.1:9/", null, null);
        await using (var client = DuoAgentClient.TryCreate() ?? throw new InvalidOperationException("The loopback Duo backend was not selected."))
        {
            var error = await ExpectDesktopError(client);
            Require(error.Code == "duo_control_token_missing", "A missing Duo control token did not fail before the network request.");
        }

        Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", "not-a-hex-token");
        await using (var client = DuoAgentClient.TryCreate() ?? throw new InvalidOperationException("The loopback Duo backend was not selected."))
        {
            var error = await ExpectDesktopError(client);
            Require(error.Code == "duo_control_token_missing", "A malformed Duo control token did not fail before the network request.");
        }

        Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", "http://192.0.2.1:8080/");
        Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", Token);
        await using (var client = DuoAgentClient.TryCreate() ?? throw new InvalidOperationException("An invalid explicit Duo endpoint was silently ignored."))
        {
            var error = await ExpectDesktopError(client);
            Require(error.Code == "duo_control_endpoint_invalid", "A non-loopback Duo endpoint did not fail before backend selection or network use.");
        }
    }

    internal static async Task TokenFileBearerHeader()
    {
        var tokenFile = Path.Combine(Path.GetTempPath(), "backdesk-duo-token-" + Guid.NewGuid().ToString("N"));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            File.WriteAllText(tokenFile, Token + "\n");
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var environment = new EnvironmentScope("http://127.0.0.1:" + port + "/", null, tokenFile);
            await using var client = DuoAgentClient.TryCreate() ?? throw new InvalidOperationException("The loopback Duo backend was not selected.");
            var accept = listener.AcceptTcpClientAsync();
            var status = client.StatusAsync(CancellationToken.None);
            using var connection = await accept.WaitAsync(TimeSpan.FromSeconds(5));
            using var stream = connection.GetStream();
            var request = await ReadHeadersAsync(stream);
            var authorization = request.Split("\r\n").FirstOrDefault(line => line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));
            Require(authorization == "Authorization: Bearer " + Token, "The Duo token file did not produce the exact bearer header.");
            await WriteJsonAsync(stream, "[]");
            var state = await status.WaitAsync(TimeSpan.FromSeconds(5));
            Require(state.Backend == "core", "The local core status response was not accepted after authentication.");
        }
        finally
        {
            listener.Stop();
            if (File.Exists(tokenFile)) File.Delete(tokenFile);
        }
    }

    internal static Task BackendSelectionPersistence()
    {
        var settingsFile = Path.Combine(Path.GetTempPath(), "backdesk-backend-" + Guid.NewGuid().ToString("N") + ".json");
        using var environment = new EnvironmentScope("http://127.0.0.1:9/", null, null);
        try
        {
            Environment.SetEnvironmentVariable("BACKDESK_BACKEND", null);
            var compatibility = BackendSelection.Load(settingsFile);
            Require(compatibility.Backend == "core" && compatibility.Source == "environment-endpoint",
                "A loopback core endpoint no longer selects the core backend when no saved backend exists.");

            Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", null);
            new BackendSettings { Backend = "child", DuoEndpoint = "http://127.0.0.1:38299/", DuoTokenFile = "token-path" }.Save(settingsFile);
            var child = BackendSelection.Load(settingsFile);
            Require(child.Backend == "child" && child.Source == "file" && child.DuoEndpoint == "http://127.0.0.1:38299/",
                "An explicit child selection did not win over the legacy Duo endpoint environment variable.");

            new BackendSettings { Backend = "core", DuoEndpoint = "http://127.0.0.1:38299/", DuoTokenFile = "token-path", DuoTemplate = "template-a", DuoCoreBundle = "bundle-path" }.Save(settingsFile);
            var core = BackendSelection.Load(settingsFile);
            Require(core.CoreSelected && core.Source == "file" && core.DuoTokenFile == "token-path" && core.DuoTemplate == "template-a",
                "A persisted core selection did not round-trip its endpoint, token file and template.");
            Require((BackendSettings.Load(settingsFile)).DuoCoreBundle == "bundle-path", "A persisted Duo selection did not round-trip its core bundle.");

            Environment.SetEnvironmentVariable("BACKDESK_BACKEND", "child");
            var overridden = BackendSelection.Load(settingsFile);
            Require(overridden.Backend == "child" && overridden.Source == "environment",
                "BACKDESK_BACKEND did not temporarily override the persisted Duo selection.");

            Environment.SetEnvironmentVariable("BACKDESK_BACKEND", "invalid");
            var invalid = BackendSelection.Load(settingsFile);
            Require(invalid.ConfigurationError is not null, "An invalid BACKDESK_BACKEND value did not produce a configuration error.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BACKDESK_BACKEND", null);
            if (File.Exists(settingsFile)) File.Delete(settingsFile);
        }
        return Task.CompletedTask;
    }

    internal static async Task DiagnosticsConfiguration()
    {
        using var environment = new EnvironmentScope("", null, null);
        var disabled = await DuoBackendDiagnostics.InspectAsync(CancellationToken.None);
        Require(!disabled.EndpointConfigured && disabled.TokenError is null && !disabled.ProbeAttempted,
            "An absent Duo endpoint was reported as a token configuration error.");

        Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", "http://192.0.2.1:8080/");
        var invalid = await DuoBackendDiagnostics.InspectAsync(CancellationToken.None);
        Require(invalid.EndpointConfigured && invalid.Endpoint is null && invalid.EndpointError is not null && !invalid.ProbeAttempted,
            "A non-loopback Duo endpoint did not produce a configuration diagnostic.");

        Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", "http://127.0.0.1:9/");
        var missingToken = await DuoBackendDiagnostics.InspectAsync(CancellationToken.None);
        Require(missingToken.Endpoint is not null && missingToken.TokenError is not null && !missingToken.ProbeAttempted,
            "A missing Duo token did not suppress the network probe.");

        Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", Token);
        var unreachable = await DuoBackendDiagnostics.InspectAsync(CancellationToken.None);
        Require(unreachable.ProbeAttempted && unreachable.ControlReachable == false && unreachable.ControlAuthenticated is null,
            "An unreachable Duo control plane was not distinguished from an authentication failure.");
    }

    internal static async Task SharedMainAgentReattachesWithoutImplicitStop()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var startPosts = 0;
        var stopPosts = 0;
        var activeState = 0;
        var previousChannel = Paths.Channel;
        Paths.SetChannel("t" + Guid.NewGuid().ToString("N"));
        using var stopped = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            try
            {
                while (!stopped.IsCancellationRequested)
                {
                    using var connection = await listener.AcceptTcpClientAsync(stopped.Token);
                    using var stream = connection.GetStream();
                    var request = await ReadHeadersAsync(stream);
                    await ReadBodyAsync(stream, request);
                    var firstLine = request.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)[0];
                    requests.Enqueue(firstLine);
                    if (firstLine.StartsWith("POST /api/agents/backdesk-main/start ", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref startPosts);
                        Volatile.Write(ref activeState, 1);
                        await WriteJsonAsync(stream, SnapshotJson());
                    }
                    else if (firstLine.StartsWith("POST /api/agents/backdesk-main/stop ", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref stopPosts);
                        Volatile.Write(ref activeState, 0);
                        await WriteJsonAsync(stream, SnapshotJson());
                    }
                    else if (firstLine.StartsWith("GET /api/agents ", StringComparison.Ordinal))
                    {
                        await WriteJsonAsync(stream, Volatile.Read(ref activeState) != 0 ? "[" + SnapshotJson() + "]" : "[]");
                    }
                    else
                    {
                        await WriteJsonAsync(stream, "{}");
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) when (stopped.IsCancellationRequested) { }
        });
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var environment = new EnvironmentScope("http://127.0.0.1:" + port + "/", Token, null);
            var first = DuoAgentClient.TryCreate() ?? throw new InvalidOperationException("The loopback core backend was not selected.");
            var firstState = await first.StartAsync(CancellationToken.None);
            Require(firstState.AgentId == "backdesk-main" && firstState.Backend == "core", "The default core client did not use the shared main agent.");

            var second = DuoAgentClient.TryCreate() ?? throw new InvalidOperationException("The second loopback core backend was not selected.");
            var secondState = await second.StartAsync(CancellationToken.None);
            Require(secondState.AgentId == "backdesk-main" && secondState.Backend == "core", "A second core client did not attach to the shared main agent.");
            await first.DisposeAsync();
            await second.DisposeAsync();

            Require(Volatile.Read(ref startPosts) == 1, "Reattaching to the shared main agent incorrectly posted another start request.");
            Require(!requests.Any(line => line.Contains("/stop", StringComparison.Ordinal)), "Disposing a core client implicitly stopped the shared main desktop.");

            var third = DuoAgentClient.TryCreate() ?? throw new InvalidOperationException("The third loopback core backend was not selected.");
            await third.StopAsync(CancellationToken.None);
            await third.DisposeAsync();
            Require(Volatile.Read(ref stopPosts) == 1, "An explicit shared desktop stop did not reach the control plane exactly once.");

            var fourth = DuoAgentClient.TryCreate() ?? throw new InvalidOperationException("The fourth loopback core backend was not selected.");
            var stoppedState = await fourth.StatusAsync(CancellationToken.None);
            Require(stoppedState.RequiresExplicitStart, "A manual shared desktop stop did not survive across core client processes.");
            var restarted = await fourth.StartAsync(CancellationToken.None);
            Require(restarted.AgentId == "backdesk-main" && restarted.Ready, "An explicit start did not clear the shared desktop stop gate.");
            await fourth.DisposeAsync();
            Require(Volatile.Read(ref startPosts) == 2, "An explicit start after a manual stop did not post exactly one new start request.");
        }
        finally
        {
            stopped.Cancel();
            listener.Stop();
            try { await server.WaitAsync(TimeSpan.FromSeconds(2)); } catch (OperationCanceledException) { }
            Paths.SetChannel(previousChannel);
        }

        static string SnapshotJson() => "{\"agentId\":\"backdesk-main\",\"instanceName\":\"BdCoreA\",\"attempt\":\"" + Guid.NewGuid().ToString("D") + "\",\"transportGeneration\":\"test-transport\",\"sessionId\":3,\"phase\":6}";
    }

    internal static async Task DiagnosticsProbe()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var environment = new EnvironmentScope("http://127.0.0.1:" + port + "/", Token, null);
            var accept = listener.AcceptTcpClientAsync();
            var inspect = DuoBackendDiagnostics.InspectAsync(CancellationToken.None);
            using var connection = await accept.WaitAsync(TimeSpan.FromSeconds(5));
            using var stream = connection.GetStream();
            var request = await ReadHeadersAsync(stream);
            Require(request.Contains("\r\nAuthorization: Bearer " + Token + "\r\n", StringComparison.Ordinal),
                "The Duo diagnostics probe did not use the configured bearer token.");
            await WriteJsonAsync(stream, "[{},{}]");
            var diagnostic = await inspect.WaitAsync(TimeSpan.FromSeconds(5));
            Require(diagnostic.ProbeAttempted && diagnostic.ControlReachable == true && diagnostic.ControlAuthenticated == true &&
                diagnostic.ControlStatus == 200 && diagnostic.AgentCount == 2 && diagnostic.ControlError is null &&
                diagnostic.TokenSource == "environment",
                "The Duo diagnostics probe did not report an authenticated control plane.");
        }
        finally { listener.Stop(); }
    }

    private static async Task<DesktopException> ExpectDesktopError(DuoAgentClient client)
    {
        try
        {
            await client.StatusAsync(CancellationToken.None);
            throw new InvalidOperationException("The Duo status request unexpectedly succeeded.");
        }
        catch (DesktopException error) { return error; }
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream)
    {
        var headerBytes = new List<byte>();
        var buffer = new byte[1];
        while (!EndsWithDoubleCrlf(headerBytes))
        {
            var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Require(read == 1, "The Duo request ended before its headers completed.");
            headerBytes.Add(buffer[0]);
        }
        return Encoding.ASCII.GetString(headerBytes.ToArray());
    }

    private static async Task ReadBodyAsync(NetworkStream stream, string headers)
    {
        var line = headers.Split("\r\n").FirstOrDefault(value => value.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        if (line is null || !int.TryParse(line["Content-Length:".Length..].Trim(), out var length) || length == 0) return;
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Require(read > 0, "The Duo request ended before its body completed.");
            offset += read;
        }
    }

    private static async Task WriteJsonAsync(NetworkStream stream, string body)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + bodyBytes.Length + "\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(response);
        await stream.WriteAsync(bodyBytes);
    }

    private static bool EndsWithDoubleCrlf(List<byte> bytes)
    {
        var count = bytes.Count;
        return count >= 4 && bytes[count - 4] == 13 && bytes[count - 3] == 10 && bytes[count - 2] == 13 && bytes[count - 1] == 10;
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly string? endpoint = Environment.GetEnvironmentVariable("BACKDESK_DUO_ENDPOINT");
        private readonly string? token = Environment.GetEnvironmentVariable("BACKDESK_DUO_TOKEN");
        private readonly string? tokenFile = Environment.GetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE");
        private readonly string? coreAgentId = Environment.GetEnvironmentVariable("BACKDESK_CORE_AGENT_ID");

        internal EnvironmentScope(string newEndpoint, string? newToken, string? newTokenFile)
        {
            Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", newEndpoint);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", newToken);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE", newTokenFile);
            Environment.SetEnvironmentVariable("BACKDESK_CORE_AGENT_ID", null);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", endpoint);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", token);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE", tokenFile);
            Environment.SetEnvironmentVariable("BACKDESK_CORE_AGENT_ID", coreAgentId);
        }
    }
}
