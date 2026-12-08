using BackDesk.Runtime;

internal static class CoreCommandChecks
{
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
}
