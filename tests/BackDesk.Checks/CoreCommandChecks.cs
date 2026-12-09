using System.Net;
using System.Net.Sockets;
using System.Text;
using BackDesk.Runtime;
using BackDesk.Runtime.SessionCore;

internal static class CoreCommandChecks
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    internal static Task TokenFormatAndHash()
    {
        var token = SessionCoreTokens.NewToken();
        Require(SessionCoreTokens.IsHexToken(token), "A generated SessionCore token is not 64 lowercase hex characters.");
        Require(token != Token, "The generated token unexpectedly repeated the fixed test token.");
        var hash = SessionCoreTokens.Sha256Hex(Token);
        Require(hash.Length == 64 && SessionCoreTokens.IsHexToken(hash), "The SessionCore token hash is not normalized lowercase hex.");
        Require(!hash.Contains(Token, StringComparison.Ordinal), "The token hash accidentally contains the plaintext token.");
        foreach (var invalid in new[] { "", Token.ToUpperInvariant(), Token[..^1] + "g", Token + "0" })
        {
            var rejected = false;
            try { SessionCoreTokens.Sha256Hex(invalid); }
            catch (ArgumentException) { rejected = true; }
            Require(rejected, "A malformed SessionCore token was accepted for hashing.");
        }
        return Task.CompletedTask;
    }

    internal static Task SessionCoreCredentialDomainNormalization()
    {
        var local = new SessionCoreInstanceConfiguration { Name = "BdCoreA", UserName = "BdCoreA" };
        Require(local.CredentialUserName() == Environment.MachineName + "\\BdCoreA",
            "The local SessionCore credential was not host-qualified for workgroup CredSSP.");
        var explicitDomain = new SessionCoreInstanceConfiguration { Name = "BdCoreA", UserName = "BdCoreA", Domain = "EXPLICIT" };
        Require(explicitDomain.CredentialUserName() == "EXPLICIT\\BdCoreA",
            "An explicit SessionCore credential domain was rewritten unexpectedly.");
        var upn = new SessionCoreInstanceConfiguration { Name = "BdCoreA", UserName = "user@example.test", Domain = "IGNORED" };
        Require(upn.CredentialUserName() == "user@example.test",
            "A UPN SessionCore credential was rewritten unexpectedly.");
        return Task.CompletedTask;
    }

    internal static async Task LegacyBundleAndUpgradeArgumentsAreRejectedBeforeHostMutation()
    {
        foreach (var arguments in new[]
        {
            new[] { "install", "--bundle", "unused" },
            new[] { "uninstall", "--bundle", "unused" },
            new[] { "repair", "unexpected" },
            new[] { "upgrade" }
        })
        {
            var rejected = false;
            try { await CoreCommand.RunAsync(arguments, new StringWriter(), CancellationToken.None); }
            catch (ArgumentException) { rejected = true; }
            Require(rejected, "The legacy bundle/upgrade command shape was accepted by SessionCore.");
        }
    }

    internal static async Task MediationArgumentsAreRejectedBeforeElevation()
    {
        foreach (var arguments in new[]
        {
            new[] { "mediation" },
            new[] { "mediation", "unknown" },
            new[] { "mediation", "status", "extra" },
            new[] { "mediation", "precheck", "extra" },
            new[] { "mediation", "install", "extra" },
            new[] { "mediation", "restore", "extra" }
        })
        {
            var rejected = false;
            try { await CoreCommand.RunAsync(arguments, new StringWriter(), CancellationToken.None); }
            catch (ArgumentException) { rejected = true; }
            Require(rejected, "A malformed core mediation command was accepted before the elevation boundary.");
        }
    }

    internal static Task MediationPrecheckInvariants()
    {
        var status = TermServiceMediationManager.Inspect();
        var precheck = TermServiceMediationManager.Evaluate();
        Require(precheck.Mediation.TermsrvPath == status.TermsrvPath, "Mediation precheck did not preserve the inspected termsrv path.");
        if (!status.TermsrvSupported || !status.PayloadPresent || !status.ServiceDllIsStock)
            Require(!precheck.CanInstall, "Mediation precheck allowed installation despite a failed hard prerequisite.");
        if (!status.ServiceDllIsStock && !status.ServiceDllIsBackDesk)
            Require(!precheck.CanRestore, "Mediation precheck allowed replacement of an unknown third-party ServiceDll value.");
        return Task.CompletedTask;
    }

    internal static Task RepairPayloadRestoreIsIdempotent()
    {
        var root = Path.Combine(Path.GetTempPath(), "backdesk-repair-check-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "install");
        var backup = Path.Combine(root, "backup");
        try
        {
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(backup);
            File.WriteAllText(Path.Combine(install, "new.txt"), "new");
            File.WriteAllText(Path.Combine(backup, "original.txt"), "original");
            var stopCalls = 0;
            SessionCoreInstaller.RestorePayloadBackup(install, backup, () => stopCalls++);
            Require(stopCalls == 1, "The repair payload restore did not invoke the service stop callback.");
            Require(File.Exists(Path.Combine(install, "original.txt")) && !File.Exists(Path.Combine(install, "new.txt")) && !Directory.Exists(backup),
                "The repair payload restore did not replace the new payload with the backup exactly once.");
            File.WriteAllText(Path.Combine(install, "survivor.txt"), "survivor");
            SessionCoreInstaller.RestorePayloadBackup(install, backup, () => stopCalls++);
            Require(stopCalls == 1 && File.Exists(Path.Combine(install, "survivor.txt")),
                "A repeated repair rollback deleted the already-restored payload.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        return Task.CompletedTask;
    }

    internal static async Task RotateTokenUsesControlPlaneWithoutTokenOutput()
    {
        var tokenFile = Path.Combine(Path.GetTempPath(), "backdesk-session-core-token-" + Guid.NewGuid().ToString("N"));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            File.WriteAllText(tokenFile, Token + "\n");
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var output = new StringWriter();
            var command = CoreCommand.RotateTokenAsync(output, new Uri("http://127.0.0.1:" + port + "/"), tokenFile, CancellationToken.None);
            using var connection = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            using var stream = connection.GetStream();
            var request = await ReadHeadersAsync(stream);
            Require(request.StartsWith("POST /api/control/token/rotate ", StringComparison.Ordinal), "core rotate-token did not call the rotation route.");
            Require(request.Contains("\r\nAuthorization: Bearer " + Token + "\r\n", StringComparison.Ordinal), "core rotate-token did not authenticate with the token file.");
            await WriteJsonAsync(stream, "{\"rotated\":true,\"tokenFile\":\"managed-token-file\"}");
            Require(await command.WaitAsync(TimeSpan.FromSeconds(5)) == 0, "core rotate-token did not complete successfully.");
            Require(output.ToString().Contains("\"rotated\":true", StringComparison.Ordinal) && !output.ToString().Contains(Token, StringComparison.Ordinal),
                "core rotate-token output did not preserve the service result or leaked the token.");
        }
        finally
        {
            listener.Stop();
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
