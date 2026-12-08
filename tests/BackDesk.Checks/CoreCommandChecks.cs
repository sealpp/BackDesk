using System.Net;
using System.Net.Sockets;
using System.Text;
using BackDesk.Runtime;

internal static class CoreCommandChecks
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    internal static async Task StatusInvokesBundleManagerWithoutHostMutation()
    {
        var root = Path.Combine(Path.GetTempPath(), "backdesk-core-command-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tools = Directory.CreateDirectory(Path.Combine(root, "tools"));
            var manager = Path.Combine(tools.FullName, "manage_agent_core.ps1");
            File.WriteAllText(manager, "Write-Output '{\"installed\":false,\"fakeManager\":true}'\n");
            using var output = new StringWriter();
            var exit = await CoreCommand.RunAsync(["status", "--bundle", root], output, CancellationToken.None);
            Require(exit == 0, "The fake core manager did not complete successfully.");
            Require(output.ToString().Contains("fakeManager", StringComparison.Ordinal), "The core status output did not come from the bundle manager.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    internal static async Task InstallRequiresBundleBeforePowerShell()
    {
        try
        {
            using var output = new StringWriter();
            await CoreCommand.RunAsync(["install"], output, CancellationToken.None);
            throw new InvalidOperationException("core install unexpectedly continued without a bundle");
        }
        catch (ArgumentException error)
        {
            Require(error.Message.Contains("--bundle", StringComparison.Ordinal), "core install did not explain the missing bundle argument");
        }
    }

    internal static async Task InstallKeepsSourceBundleForLaterManagement()
    {
        var root = Path.Combine(Path.GetTempPath(), "backdesk-core-command-" + Guid.NewGuid().ToString("N"));
        var settingsPath = BackendSettings.FilePath;
        var originalSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
        try
        {
            var tools = Directory.CreateDirectory(Path.Combine(root, "tools"));
            var manager = Path.Combine(tools.FullName, "manage_agent_core.ps1");
            var json = "{\"succeeded\":true,\"endpoint\":\"http://127.0.0.1:38299/\",\"tokenFile\":\"token-file\",\"coreBundle\":\"C:\\\\installed-core\"}";
            File.WriteAllText(manager, "Write-Output '" + json.Replace("'", "''") + "'\n");
            using var output = new StringWriter();
            var exit = await CoreCommand.RunAsync(["install", "--bundle", root], output, CancellationToken.None);
            Require(exit == 0, "The fake core install did not complete successfully.");
            var settings = BackendSettings.Load();
            Require(settings.Backend == "duo" && settings.DuoEndpoint == "http://127.0.0.1:38299/" && settings.DuoTokenFile == "token-file",
                "The fake core install did not persist the Duo endpoint and token file.");
            Require(settings.DuoCoreBundle == Path.GetFullPath(root), "core install replaced the source bundle with the removable installation directory.");
        }
        finally
        {
            if (originalSettings is null)
            {
                if (File.Exists(settingsPath)) File.Delete(settingsPath);
            }
            else File.WriteAllText(settingsPath, originalSettings);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    internal static async Task UpgradeInvokesManagerAndRefreshesSourceBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), "backdesk-core-command-" + Guid.NewGuid().ToString("N"));
        var settingsPath = BackendSettings.FilePath;
        var originalSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
        try
        {
            var tools = Directory.CreateDirectory(Path.Combine(root, "tools"));
            var manager = Path.Combine(tools.FullName, "manage_agent_core.ps1");
            var json = "{\"succeeded\":true,\"operation\":\"upgrade\",\"endpoint\":\"http://127.0.0.1:38299/\",\"tokenFile\":\"token-file\",\"coreBundle\":\"C:\\\\installed-core\"}";
            File.WriteAllText(manager, "Write-Output '" + json.Replace("'", "''") + "'\n");
            using var output = new StringWriter();
            var exit = await CoreCommand.RunAsync(["upgrade", "--bundle", root], output, CancellationToken.None);
            Require(exit == 0, "The fake core upgrade did not complete successfully.");
            var settings = BackendSettings.Load();
            Require(settings.Backend == "duo" && settings.DuoEndpoint == "http://127.0.0.1:38299/" && settings.DuoTokenFile == "token-file",
                "The fake core upgrade did not refresh the Duo endpoint and token file.");
            Require(settings.DuoCoreBundle == Path.GetFullPath(root), "core upgrade did not retain the upgraded source bundle.");
        }
        finally
        {
            if (originalSettings is null)
            {
                if (File.Exists(settingsPath)) File.Delete(settingsPath);
            }
            else File.WriteAllText(settingsPath, originalSettings);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    internal static async Task RotateTokenUsesControlPlaneWithoutBundleOrTokenOutput()
    {
        var tokenFile = Path.Combine(Path.GetTempPath(), "backdesk-rotate-token-" + Guid.NewGuid().ToString("N"));
        var settingsPath = BackendSettings.FilePath;
        var originalSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
        var originalEndpoint = Environment.GetEnvironmentVariable("BACKDESK_DUO_ENDPOINT");
        var originalToken = Environment.GetEnvironmentVariable("BACKDESK_DUO_TOKEN");
        var originalTokenFile = Environment.GetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            File.WriteAllText(tokenFile, Token);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", null);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", null);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE", null);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            new BackendSettings { Backend = "duo", DuoEndpoint = "http://127.0.0.1:" + port + "/", DuoTokenFile = tokenFile }.Save(settingsPath);
            using var output = new StringWriter();
            var command = CoreCommand.RunAsync(["rotate-token"], output, CancellationToken.None);
            using var connection = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            using var stream = connection.GetStream();
            var request = await ReadHeadersAsync(stream);
            Require(request.StartsWith("POST /api/control/token/rotate ", StringComparison.Ordinal), "core rotate-token did not call the rotation route");
            Require(request.Contains("\r\nAuthorization: Bearer " + Token + "\r\n", StringComparison.Ordinal), "core rotate-token did not authenticate with the token file");
            await WriteJsonAsync(stream, "{\"rotated\":true,\"tokenFile\":\"managed-token-file\",\"previousTokenRevoked\":true}");
            Require(await command.WaitAsync(TimeSpan.FromSeconds(5)) == 0, "core rotate-token did not complete successfully");
            Require(output.ToString().Contains("\"rotated\":true", StringComparison.Ordinal) && !output.ToString().Contains(Token, StringComparison.Ordinal),
                "core rotate-token output did not preserve the service result or leaked the token");

            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", Token);
            try
            {
                await CoreCommand.RunAsync(["rotate-token"], new StringWriter(), CancellationToken.None);
                throw new InvalidOperationException("core rotate-token unexpectedly accepted an environment token");
            }
            catch (DesktopException error)
            {
                Require(error.Code == "duo_token_rotation_requires_file", "core rotate-token did not refuse environment-token authentication");
            }
        }
        finally
        {
            listener.Stop();
            Environment.SetEnvironmentVariable("BACKDESK_DUO_ENDPOINT", originalEndpoint);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN", originalToken);
            Environment.SetEnvironmentVariable("BACKDESK_DUO_TOKEN_FILE", originalTokenFile);
            if (originalSettings is null)
            {
                if (File.Exists(settingsPath)) File.Delete(settingsPath);
            }
            else File.WriteAllText(settingsPath, originalSettings);
            if (File.Exists(tokenFile)) File.Delete(tokenFile);
        }
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream)
    {
        var headerBytes = new List<byte>();
        var buffer = new byte[1];
        while (!EndsWithDoubleCrlf(headerBytes))
        {
            var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Require(read == 1, "The rotation request ended before its headers completed.");
            headerBytes.Add(buffer[0]);
        }
        return Encoding.ASCII.GetString(headerBytes.ToArray());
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
}
