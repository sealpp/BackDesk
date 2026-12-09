using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

namespace BackDesk.Runtime.SessionCore;

internal sealed record SessionCoreStartupConfiguration
{
    public bool SuppressRunStartupEntries { get; init; } = true;
    public bool SuppressRunOnceStartupEntries { get; init; } = true;
    public string[] AllowedStartupItems { get; init; } = [];

    internal SessionCoreStartupConfiguration Normalize() => this with
    {
        AllowedStartupItems = (AllowedStartupItems ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value) && value.Length <= 128)
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray()
    };
}

internal sealed record SessionCoreStartupItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Source { get; init; }
    public required string Location { get; init; }
    public required string TargetPath { get; init; }
    public bool Allowed { get; init; }
    public bool Blocked { get; init; }
    public string? BlockError { get; init; }
}

internal sealed record SessionCoreStartupItemsSnapshot
{
    public required SessionCoreStartupConfiguration Configuration { get; init; }
    public required SessionCoreStartupItem[] Items { get; init; }
}

internal static class SessionCoreManagedUserHardening
{
    private sealed record BlockState
    {
        public string[] Files { get; init; } = [];
        public string[] Directories { get; init; } = [];
        public Dictionary<string, string> Errors { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed record StartupCandidate(string Name, string Source, string Location, string TargetPath);

    private static readonly object ExecutionBlockGate = new();

    private static string StateFile(string stateDirectory) => Path.Combine(stateDirectory, "managed-user-startup-blocks.json");
    private static string ConfigurationFile(string stateDirectory) => Path.Combine(stateDirectory, "managed-user-startup-config.json");

    internal static void Apply(SessionCoreInstanceConfiguration instance, string stateDirectory)
    {
        var account = AccountSid(instance);
        var configuration = ReadConfiguration(stateDirectory);
        ConfigureProfile(instance, account, configuration);
        ApplyExecutionBlocks([account.Value], stateDirectory, configuration);
    }

    internal static SessionCoreStartupItemsSnapshot Inspect(string stateDirectory)
    {
        var configuration = ReadConfiguration(stateDirectory);
        return new SessionCoreStartupItemsSnapshot
        {
            Configuration = configuration,
            Items = MaterializeItems(configuration, ReadState(stateDirectory))
        };
    }

    internal static SessionCoreStartupItemsSnapshot SaveAndApply(SessionCoreStartupConfiguration configuration,
        IEnumerable<SessionCoreInstanceConfiguration> instances, string stateDirectory)
    {
        var normalized = configuration.Normalize();
        WriteConfiguration(stateDirectory, normalized);
        var sids = instances.Select(instance => AccountSid(instance).Value).ToArray();
        ApplyExecutionBlocks(sids, stateDirectory, normalized);
        return Inspect(stateDirectory);
    }

    internal static void RemoveAll(IEnumerable<SessionCoreManagedAccount> accounts, string stateDirectory)
    {
        var sids = accounts.Select(value => value.Sid).ToArray();
        var state = ReadState(stateDirectory);
        foreach (var file in state.Files) RemoveRules(file, sids);
        foreach (var directory in state.Directories) RemoveRules(directory, sids);
    }

    internal static SecurityIdentifier AccountSid(SessionCoreInstanceConfiguration instance)
    {
        var name = string.IsNullOrWhiteSpace(instance.Domain) || instance.Domain == "." ? instance.UserName : instance.Domain + "\\" + instance.UserName;
        return (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier));
    }

    private static void ConfigureProfile(SessionCoreInstanceConfiguration instance, SecurityIdentifier sid, SessionCoreStartupConfiguration configuration)
    {
        var profilePath = EnsureProfile(sid.Value, instance.UserName);
        var hiveName = sid.Value;
        var loaded = false;
        if (Registry.Users.OpenSubKey(hiveName, writable: false) is null)
        {
            var temporaryHive = "BackDeskProfile-" + sid.Value.Replace('-', '_');
            var hiveFile = Path.Combine(profilePath, "NTUSER.DAT");
            if (!File.Exists(hiveFile)) throw new IOException("The managed user profile hive was not created: " + hiveFile);
            RunReg(@"load HKU\" + temporaryHive + " \"" + hiveFile + "\"");
            hiveName = temporaryHive;
            loaded = true;
        }

        try
        {
            using var hive = Registry.Users.OpenSubKey(hiveName, writable: true)
                ?? throw new IOException("The managed user registry hive is unavailable.");
            SetDword(hive, @"Software\Policies\Microsoft\Windows\OOBE", "DisablePrivacyExperience", 1);
            SetDword(hive, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "DisableCurrentUserRun", configuration.SuppressRunStartupEntries ? 1 : 0);
            SetDword(hive, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "DisableCurrentUserRunOnce", configuration.SuppressRunOnceStartupEntries ? 1 : 0);
            SetString(hive, @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location", "Value", "Deny");
            SetDword(hive, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
            SetDword(hive, @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0);
            SetDword(hive, @"Software\Microsoft\Input\TIPC", "Enabled", 0);
            SetDword(hive, @"Software\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1);
            SetDword(hive, @"Software\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1);
            SetDword(hive, @"Software\Microsoft\InputPersonalization\TrainedDataStore", "HarvestContacts", 0);
            SetDword(hive, @"Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0);
            SetDword(hive, @"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy", "HasAccepted", 0);
        }
        finally
        {
            if (loaded) RunReg(@"unload HKU\" + hiveName);
        }
    }

    private static string EnsureProfile(string sid, string userName)
    {
        var existing = ExistingProfilePath(sid);
        if (existing is not null) return existing;
        var buffer = new System.Text.StringBuilder(260);
        var result = CreateProfile(sid, userName, buffer, (uint)buffer.Capacity);
        if (result < 0)
        {
            existing = ExistingProfilePath(sid);
            if (existing is not null) return existing;
            throw new InvalidOperationException("CreateProfile failed for the managed user (hr=0x" + result.ToString("x8") + ").");
        }
        var path = buffer.ToString().TrimEnd('\0');
        if (string.IsNullOrWhiteSpace(path)) path = ExistingProfilePath(sid) ?? Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") + "\\", "Users", userName);
        return path;
    }

    private static string? ExistingProfilePath(string sid)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid, writable: false);
        var path = key?.GetValue("ProfileImagePath") as string;
        return string.IsNullOrWhiteSpace(path) ? null : Environment.ExpandEnvironmentVariables(path);
    }

    private static void SetDword(RegistryKey hive, string path, string name, int value)
    {
        using var key = hive.CreateSubKey(path, writable: true);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void SetString(RegistryKey hive, string path, string name, string value)
    {
        using var key = hive.CreateSubKey(path, writable: true);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private static void ApplyExecutionBlocks(string[] sids, string stateDirectory, SessionCoreStartupConfiguration configuration)
    {
        lock (ExecutionBlockGate)
        {
            var allowed = configuration.AllowedStartupItems.ToHashSet(StringComparer.Ordinal);
            var desiredFiles = EnumerateItems()
                .Where(item => !allowed.Contains(item.Id))
                .Select(item => item.TargetPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var previous = ReadState(stateDirectory);

            var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var appliedFiles = new List<string>();
            foreach (var file in desiredFiles)
            {
                try { AddRules(file, sids); appliedFiles.Add(file); }
                catch (Exception error) { errors[file] = error.Message; }
            }
            foreach (var file in previous.Files.Except(desiredFiles, StringComparer.OrdinalIgnoreCase)) RemoveRules(file, sids);
            foreach (var directory in previous.Directories) RemoveRules(directory, sids);
            WriteState(stateDirectory, new BlockState { Files = [.. appliedFiles], Errors = errors });
        }
    }

    private static SessionCoreStartupItem[] MaterializeItems(SessionCoreStartupConfiguration configuration, BlockState state)
    {
        var allowed = configuration.AllowedStartupItems.ToHashSet(StringComparer.Ordinal);
        return EnumerateItems()
            .Select(item => item with
            {
                Allowed = allowed.Contains(item.Id),
                Blocked = !allowed.Contains(item.Id),
                BlockError = state.Errors.TryGetValue(item.TargetPath, out var error) ? error : null
            })
            .ToArray();
    }

    private static SessionCoreStartupItem[] EnumerateItems()
    {
        var candidates = ScheduledTaskCandidates()
            .Concat(CommonStartupCandidates())
            .Concat(MachineRunCandidates())
            .Where(candidate => IsBlockableTarget(candidate.TargetPath))
            .ToArray();
        return candidates
            .GroupBy(candidate => NormalizePath(candidate.TargetPath), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                var target = NormalizePath(first.TargetPath);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant()))).ToLowerInvariant();
                var sources = group.Select(value => value.Source).Distinct(StringComparer.Ordinal).ToArray();
                var locations = group.Select(value => value.Location).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return new SessionCoreStartupItem
                {
                    Id = "target-" + hash[..16],
                    Name = first.Name,
                    Source = string.Join("+", sources),
                    Location = string.Join(" | ", locations),
                    TargetPath = target
                };
            })
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<StartupCandidate> ScheduledTaskCandidates()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks");
        if (!Directory.Exists(root)) yield break;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            XDocument document;
            try { document = XDocument.Load(file); }
            catch { continue; }
            var ns = document.Root?.Name.Namespace;
            if (ns is null) continue;
            var triggers = document.Descendants(ns + "LogonTrigger").ToArray();
            if (triggers.Length == 0) continue;
            if (!triggers.Any(trigger => string.IsNullOrWhiteSpace(trigger.Element(ns + "UserId")?.Value))) continue;
            var location = "\\" + Path.GetRelativePath(root, file);
            foreach (var command in document.Descendants(ns + "Exec").Select(action => action.Element(ns + "Command")?.Value).OfType<string>())
            {
                var executable = ExecutableFromCommand(command);
                if (executable is not null)
                    yield return new StartupCandidate(Path.GetFileNameWithoutExtension(executable), "scheduled-task", location, executable);
            }
        }
    }

    private static IEnumerable<StartupCandidate> CommonStartupCandidates()
    {
        var startupDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", "StartUp");
        if (!Directory.Exists(startupDirectory)) yield break;
        foreach (var file in Directory.EnumerateFiles(startupDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetFileName(file), "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            yield return new StartupCandidate(Path.GetFileName(file), "common-startup", file, file);
        }
    }

    private static IEnumerable<StartupCandidate> MachineRunCandidates()
    {
        string[] keys =
        [
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce"
        ];
        foreach (var keyPath in keys)
        {
            using var key = Registry.LocalMachine.OpenSubKey(keyPath, writable: false);
            if (key is null) continue;
            foreach (var valueName in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(valueName) || key.GetValue(valueName) is not string command) continue;
                var executable = ExecutableFromCommand(command);
                if (executable is not null)
                    yield return new StartupCandidate(valueName, keyPath.Contains("RunOnce", StringComparison.OrdinalIgnoreCase) ? "machine-runonce" : "machine-run", keyPath + "\\" + valueName, executable);
            }
        }
    }

    internal static string? ExecutableFromCommand(string command)
    {
        var expanded = Environment.ExpandEnvironmentVariables(command.Trim());
        if (expanded.StartsWith('"'))
        {
            var end = expanded.IndexOf('"', 1);
            if (end > 1) return ExistingFullPath(expanded[1..end]);
            return null;
        }
        var parts = expanded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var count = parts.Length; count > 0; count--)
        {
            var candidate = string.Join(' ', parts.Take(count));
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static string? ExistingFullPath(string path)
    {
        try { return File.Exists(path) ? Path.GetFullPath(path) : null; }
        catch { return null; }
    }

    private static string NormalizePath(string path) => Path.GetFullPath(path).TrimEnd('\\');

    private static bool IsBlockableTarget(string path)
    {
        if (!File.Exists(path)) return false;
        var full = NormalizePath(path);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var install = SessionCoreLayout.InstallDirectory.TrimEnd('\\') + "\\";
        return !full.StartsWith(windows, StringComparison.OrdinalIgnoreCase) &&
            !full.StartsWith(install, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddRules(string path, string[] sids)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        foreach (var sid in sids)
        {
            RemoveRule(path, sid);
            RunIcacls(path, "/deny", "*" + sid + ":(RD,X)");
        }
    }

    private static void RemoveRules(string path, string[] sids)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        foreach (var sid in sids) RemoveRule(path, sid);
    }

    private static void RemoveRule(string path, string sid) => RunIcacls(path, true, "/remove:d", "*" + sid);

    private static void RunIcacls(string path, params string[] arguments) => RunIcacls(path, allowFailure: false, arguments);

    private static void RunIcacls(string path, bool allowFailure, params string[] arguments)
    {
        var start = new ProcessStartInfo("icacls.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(path);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("/Q");
        using var process = Process.Start(start) ?? throw new IOException("Could not start icacls.exe.");
        process.WaitForExit(10000);
        if (!process.HasExited) { process.Kill(entireProcessTree: true); throw new TimeoutException("icacls.exe timed out."); }
        if (process.ExitCode != 0 && !allowFailure) throw new IOException("icacls.exe failed for " + path + ": " + process.StandardError.ReadToEnd().Trim());
    }

    private static SessionCoreStartupConfiguration ReadConfiguration(string stateDirectory)
    {
        try
        {
            return (JsonSerializer.Deserialize<SessionCoreStartupConfiguration>(File.ReadAllText(ConfigurationFile(stateDirectory)), Paths.Json) ?? new()).Normalize();
        }
        catch { return new SessionCoreStartupConfiguration(); }
    }

    private static void WriteConfiguration(string stateDirectory, SessionCoreStartupConfiguration configuration)
    {
        Directory.CreateDirectory(stateDirectory);
        var path = ConfigurationFile(stateDirectory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(configuration.Normalize(), Paths.Json));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static BlockState ReadState(string stateDirectory)
    {
        try { return JsonSerializer.Deserialize<BlockState>(File.ReadAllText(StateFile(stateDirectory)), Paths.Json) ?? new(); }
        catch { return new(); }
    }

    private static void WriteState(string stateDirectory, BlockState state)
    {
        Directory.CreateDirectory(stateDirectory);
        File.WriteAllText(StateFile(stateDirectory), JsonSerializer.Serialize(state, Paths.Json));
    }

    private static void RunReg(string arguments)
    {
        var start = new ProcessStartInfo("reg.exe", arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        using var process = Process.Start(start) ?? throw new IOException("Could not start reg.exe.");
        process.WaitForExit(10000);
        if (!process.HasExited) { process.Kill(entireProcessTree: true); throw new TimeoutException("reg.exe timed out."); }
        if (process.ExitCode != 0) throw new IOException("reg.exe failed: " + process.StandardError.ReadToEnd().Trim());
    }

    [System.Runtime.InteropServices.DllImport("userenv.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CreateProfile(string userSid, string userName, System.Text.StringBuilder profilePath, uint profilePathLength);
}
