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
            var headerBytes = new List<byte>();
            var buffer = new byte[1];
            while (!EndsWithDoubleCrlf(headerBytes))
            {
                var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Require(read == 1, "The Duo status request ended before its headers completed.");
                headerBytes.Add(buffer[0]);
            }
            var request = Encoding.ASCII.GetString(headerBytes.ToArray());
            var authorization = request.Split("\r\n").FirstOrDefault(line => line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));
            Require(authorization == "Authorization: Bearer " + Token, "The Duo token file did not produce the exact bearer header.");
            var body = "[]"u8.ToArray();
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response);
            await stream.WriteAsync(body);
            var state = await status.WaitAsync(TimeSpan.FromSeconds(5));
            Require(state.Backend == "duo", "The local Duo status response was not accepted after authentication.");
        }
        finally
        {
            listener.Stop();
            if (File.Exists(tokenFile)) File.Delete(tokenFile);
        }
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

        internal EnvironmentScope(string newEndpoint, string? newToken, string? newTokenFile)
        {
            Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", newEndpoint);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", newToken);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE", newTokenFile);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", endpoint);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", token);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE", tokenFile);
        }
    }
}
