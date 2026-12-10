using System.Net;
using System.Net.Http.Headers;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace BackDesk.Runtime.SessionCore;

internal sealed record SessionCoreManagementResult
{
    public required string Operation { get; init; }
    public required bool Succeeded { get; init; }
    public required bool Elevated { get; init; }
    public string? InstallDirectory { get; init; }
    public string? StateDirectory { get; init; }
    public string? ServiceName { get; init; }
    public string? ControlEndpoint { get; init; }
    public string? TokenFile { get; init; }
    public string? Error { get; init; }
    public string? Warning { get; init; }
    public string[] CompletedSteps { get; init; } = [];
    public string[] RolledBackSteps { get; init; } = [];
}

internal sealed record SessionCoreTransactionStep(string Id, Action Apply, Action Rollback);

internal static class SessionCoreTransaction
{
    internal sealed record Entry
    {
        public required string Operation { get; init; }
        public required string Status { get; init; }
        public required string At { get; init; }
        public string? Step { get; init; }
        public string? Error { get; init; }
    }

    internal static void Execute(string operation, IEnumerable<SessionCoreTransactionStep> steps, List<string> completed, List<string> rolledBack)
    {
        var applied = new List<SessionCoreTransactionStep>();
        Append(new Entry { Operation = operation, Status = "started", At = Timestamp() });
        try
        {
            foreach (var step in steps)
            {
                Append(new Entry { Operation = operation, Status = "stepStarted", Step = step.Id, At = Timestamp() });
                step.Apply();
                applied.Add(step);
                completed.Add(step.Id);
                Append(new Entry { Operation = operation, Status = "stepApplied", Step = step.Id, At = Timestamp() });
            }
            Append(new Entry { Operation = operation, Status = "committed", At = Timestamp() });
        }
        catch (Exception error)
        {
            Append(new Entry { Operation = operation, Status = "failed", Error = error.Message, At = Timestamp() });
            foreach (var step in applied.AsEnumerable().Reverse())
            {
                try
                {
                    step.Rollback();
                    rolledBack.Add(step.Id);
                    Append(new Entry { Operation = operation, Status = "stepRolledBack", Step = step.Id, At = Timestamp() });
                }
                catch (Exception rollbackError)
                {
                    Append(new Entry { Operation = operation, Status = "rollbackConflict", Step = step.Id, Error = rollbackError.Message, At = Timestamp() });
                    throw new InvalidOperationException("SessionCore rollback conflict at " + step.Id + ": " + rollbackError.Message, rollbackError);
                }
            }
            Append(new Entry { Operation = operation, Status = "rolledBack", At = Timestamp() });
            throw;
        }
    }

    private static string Timestamp() => DateTimeOffset.UtcNow.ToString("O");

    private static void Append(Entry entry)
    {
        Directory.CreateDirectory(SessionCoreLayout.MachineStateDirectory);
        File.AppendAllText(SessionCoreLayout.TransactionJournalFile, JsonSerializer.Serialize(entry, Paths.Json) + Environment.NewLine);
    }
}

internal static class SessionCoreInstaller
{
    internal static bool IsAdministrator => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    internal static SessionCoreManagementResult Install()
    {
        RequireAdministrator();
        var completed = new List<string>();
        var rolledBack = new List<string>();
        try
        {
            if (SessionCoreServiceControl.Exists(SessionCoreLayout.ServiceName) || File.Exists(SessionCoreLayout.MetadataFile))
                throw new InvalidOperationException("BackDesk SessionCore is already installed; use upgrade/repair or uninstall first.");

            var token = SessionCoreTokens.NewToken();
            var tokenHash = SessionCoreTokens.Sha256Hex(token);
            var ownerSid = SessionCoreLayout.UserTokenOwnerSid;
            if (string.IsNullOrWhiteSpace(ownerSid)) throw new InvalidOperationException("The installing Windows user has no SID.");
            IReadOnlyList<(SessionCoreManagedAccount Account, string Password)> provisioned = [];

            var steps = new List<SessionCoreTransactionStep>
            {
                new("create-state-directory",
                    () => Directory.CreateDirectory(SessionCoreLayout.MachineStateDirectory),
                    () => RemoveDirectoryIfOwned(SessionCoreLayout.MachineStateDirectory)),
                new("publish-payload", PublishPayload, () => RemoveDirectoryIfOwned(SessionCoreLayout.InstallDirectory)),
                new("provision-session-accounts",
                    () => provisioned = ProvisionSessionAccounts(),
                    () => { }),
                new("write-machine-registry", WriteMachineRegistry, DeleteMachineRegistry),
                new("write-control-token", () => SessionCoreTokens.WriteUserTokenFile(SessionCoreLayout.UserTokenFile, ownerSid, token),
                    () => DeleteFileIfExists(SessionCoreLayout.UserTokenFile)),
                new("write-service-settings", () => WriteServiceSettings(tokenHash), () => DeleteFileIfExists(SessionCoreLayout.ServiceSettingsFile)),
                new("write-installation-metadata", () => WriteInstallationMetadata(provisioned.Select(value => value.Account).ToArray()), () => DeleteFileIfExists(SessionCoreLayout.MetadataFile)),
                new("create-service", CreateService, () => SessionCoreServiceControl.Delete(SessionCoreLayout.ServiceName)),
                new("start-service", StartAndVerifyService, () => StopServiceBestEffort())
            };
            SessionCoreTransaction.Execute("install", steps, completed, rolledBack);
            return Result("install", true, completed, rolledBack, null);
        }
        catch (Exception error)
        {
            return Result("install", false, completed, rolledBack, error.Message);
        }
    }

    internal static SessionCoreManagementResult Uninstall()
    {
        RequireAdministrator();
        var completed = new List<string>();
        var rolledBack = new List<string>();
        try
        {
            if (TermServiceMediationManager.Inspect().ServiceDllIsBackDesk)
            {
                var mediationRestore = TermServiceMediationManager.Restore();
                if (!mediationRestore.Succeeded)
                    throw new InvalidOperationException("TermService mediation must be restored before the SessionCore payload can be removed: " + mediationRestore.Error);
                completed.Add("restore-termservice-mediation");
            }

            var accounts = ReadManagedAccounts();
            var steps = new List<SessionCoreTransactionStep>
            {
                new("stop-service", () => SessionCoreServiceControl.Stop(SessionCoreLayout.ServiceName, TimeSpan.FromSeconds(20)), () => { }),
                new("delete-service", () => SessionCoreServiceControl.Delete(SessionCoreLayout.ServiceName), () => { }),
                new("remove-managed-user-startup-blocks", () => SessionCoreManagedUserHardening.RemoveAll(accounts, SessionCoreLayout.MachineStateDirectory), () => { }),
                new("delete-managed-accounts", () => SessionCoreAccounts.DeleteAll(accounts), () => { }),
                new("delete-machine-registry", DeleteMachineRegistry, () => { }),
                new("delete-installation-payload", () => RemoveDirectoryIfOwned(SessionCoreLayout.InstallDirectory), () => { }),
                new("delete-machine-state", () => RemoveDirectoryIfOwned(SessionCoreLayout.MachineStateDirectory), () => { }),
                new("delete-control-token", () => DeleteFileIfExists(SessionCoreLayout.UserTokenFile), () => { })
            };
            SessionCoreTransaction.Execute("uninstall", steps, completed, rolledBack);
            RemoveDirectoryIfOwned(SessionCoreLayout.MachineStateDirectory);
            return Result("uninstall", true, completed, rolledBack, null);
        }
        catch (Exception error)
        {
            return Result("uninstall", false, completed, rolledBack, error.Message);
        }
    }

    internal static SessionCoreManagementResult Repair()
    {
        RequireAdministrator();
        var completed = new List<string>();
        var rolledBack = new List<string>();
        var backupDirectory = SessionCoreLayout.InstallDirectory.TrimEnd('\\') + ".repair-" + Guid.NewGuid().ToString("N");
        try
        {
            if (!File.Exists(SessionCoreLayout.MetadataFile) || !SessionCoreServiceControl.Exists(SessionCoreLayout.ServiceName))
                throw new InvalidOperationException("BackDesk SessionCore is not installed; use install instead of repair.");
            if (!Directory.Exists(SessionCoreLayout.InstallDirectory))
                throw new InvalidOperationException("The SessionCore installation directory is missing: " + SessionCoreLayout.InstallDirectory);
            if (TermServiceMediationManager.Inspect().ServiceDllIsBackDesk)
                throw new InvalidOperationException("Restore TermService mediation before repairing the SessionCore payload.");
            if (string.Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\'), Path.GetFullPath(SessionCoreLayout.InstallDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("core repair must run from a separate packaged payload, not from the installation directory.");

            var metadata = JsonSerializer.Deserialize<SessionCoreInstallation>(File.ReadAllText(SessionCoreLayout.MetadataFile), Paths.Json)
                ?? throw new InvalidOperationException("The SessionCore installation metadata is unreadable.");
            using (var machineKey = Registry.LocalMachine.OpenSubKey(SessionCoreLayout.RegistryKeyPath, writable: false))
            {
                if (machineKey is null) throw new InvalidOperationException("The SessionCore machine registry key is missing; repair cannot safely update a partial installation.");
            }
            var originalRegistryVersion = ReadMachineRegistryVersion();
            var originallyRunning = SessionCoreServiceControl.Query(SessionCoreLayout.ServiceName).State == SessionCoreServiceState.Running;

            var steps = new List<SessionCoreTransactionStep>
            {
                new("stop-service", () => SessionCoreServiceControl.Stop(SessionCoreLayout.ServiceName, TimeSpan.FromSeconds(20)), () => StartSessionCoreIfNeeded(originallyRunning)),
                new("move-current-payload", () => Directory.Move(SessionCoreLayout.InstallDirectory, backupDirectory), () => RestorePayloadBackup(SessionCoreLayout.InstallDirectory, backupDirectory, StopServiceBestEffort)),
                new("publish-repair-payload", PublishPayload, () => RestorePayloadBackup(SessionCoreLayout.InstallDirectory, backupDirectory, StopServiceBestEffort)),
                new("update-installation-metadata", () => WriteJson(SessionCoreLayout.MetadataFile, metadata with { Version = BuildInfo.Version }), () => WriteJson(SessionCoreLayout.MetadataFile, metadata)),
                new("update-machine-registry", WriteMachineRegistry, () => WriteMachineRegistryVersion(originalRegistryVersion)),
                new("provision-session-accounts", () => ProvisionSessionAccounts(), () => { }),
                new("start-service", StartAndVerifyService, () => StopServiceBestEffort()),
                new("restore-original-service-state", () => RestoreInitialSessionCoreState(originallyRunning), () => { })
            };
            SessionCoreTransaction.Execute("repair", steps, completed, rolledBack);
            string? cleanupWarning = null;
            try
            {
                if (Directory.Exists(backupDirectory)) Directory.Delete(backupDirectory, recursive: true);
                completed.Add("cleanup-repair-backup");
            }
            catch (Exception cleanupError)
            {
                cleanupWarning = "The repair payload backup could not be removed and remains at " + backupDirectory + ": " + cleanupError.Message;
            }
            return Result("repair", true, completed, rolledBack, null, cleanupWarning);
        }
        catch (Exception error)
        {
            return Result("repair", false, completed, rolledBack, error.Message);
        }
    }

    private static SessionCoreManagedAccount[] ReadManagedAccounts()
    {
        if (!File.Exists(SessionCoreLayout.MetadataFile)) return [];
        var metadata = JsonSerializer.Deserialize<SessionCoreInstallation>(File.ReadAllText(SessionCoreLayout.MetadataFile), Paths.Json);
        return metadata?.Accounts ?? [];
    }

    private static SessionCoreManagementResult Result(string operation, bool succeeded, List<string> completed, List<string> rolledBack, string? error, string? warning = null) => new()
    {
        Operation = operation,
        Succeeded = succeeded,
        Elevated = true,
        InstallDirectory = SessionCoreLayout.InstallDirectory,
        StateDirectory = SessionCoreLayout.MachineStateDirectory,
        ServiceName = SessionCoreLayout.ServiceName,
        ControlEndpoint = SessionCoreLayout.ControlUri.ToString(),
        TokenFile = SessionCoreLayout.UserTokenFile,
        Error = error,
        Warning = warning,
        CompletedSteps = [.. completed],
        RolledBackSteps = [.. rolledBack]
    };

    private static void RequireAdministrator()
    {
        if (!IsAdministrator) throw new UnauthorizedAccessException("SessionCore machine management requires an elevated administrator process.");
    }

    internal static void RestorePayloadBackup(string installDirectory, string backupDirectory, Action stopService)
    {
        if (!Directory.Exists(backupDirectory)) return;
        stopService();
        if (Directory.Exists(installDirectory)) Directory.Delete(installDirectory, recursive: true);
        Directory.Move(backupDirectory, installDirectory);
    }

    private static void StartSessionCoreIfNeeded(bool originallyRunning)
    {
        if (originallyRunning) SessionCoreServiceControl.Start(SessionCoreLayout.ServiceName, TimeSpan.FromSeconds(20));
    }

    private static void RestoreInitialSessionCoreState(bool originallyRunning)
    {
        if (!originallyRunning) SessionCoreServiceControl.Stop(SessionCoreLayout.ServiceName, TimeSpan.FromSeconds(20));
    }

    private static string? ReadMachineRegistryVersion()
    {
        using var key = Registry.LocalMachine.OpenSubKey(SessionCoreLayout.RegistryKeyPath, writable: false);
        return key?.GetValue("Version") as string;
    }

    private static void WriteMachineRegistryVersion(string? version)
    {
        using var key = Registry.LocalMachine.OpenSubKey(SessionCoreLayout.RegistryKeyPath, writable: true)
            ?? throw new InvalidOperationException("The SessionCore machine registry key is missing.");
        if (version is null) key.DeleteValue("Version", throwOnMissingValue: false);
        else key.SetValue("Version", version, RegistryValueKind.String);
    }

    private static void PublishPayload()
    {
        var source = AppContext.BaseDirectory;
        var target = SessionCoreLayout.InstallDirectory;
        if (string.Equals(Path.GetFullPath(source).TrimEnd('\\'), Path.GetFullPath(target).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException("The SessionCore installation directory is not empty: " + target);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(target, name), overwrite: false);
        }
        foreach (var directoryName in new[] { "driver", "runtimes" })
        {
            var sourceDirectory = Path.Combine(source, directoryName);
            if (Directory.Exists(sourceDirectory)) CopyDirectory(sourceDirectory, Path.Combine(target, directoryName));
        }
        if (!File.Exists(SessionCoreLayout.ServiceExecutable)) throw new IOException("The payload publication did not produce " + SessionCoreLayout.ServiceExecutable);
    }

    private static IReadOnlyList<(SessionCoreManagedAccount Account, string Password)> ProvisionSessionAccounts()
    {
        // Idempotent: existing accounts with stored credentials are reused, so repair/upgrade
        // extends the pool instead of failing or duplicating. Instance configuration is merged.
        var provisioned = SessionCoreAccounts.EnsureAll(SessionCoreLayout.MachineStateDirectory);
        var merged = new List<SessionCoreInstanceConfiguration>();
        var path = SessionCoreHostConfiguration.PathFor(SessionCoreLayout.MachineStateDirectory);
        var limit = 0;
        if (File.Exists(path))
        {
            var existing = SessionCoreHostConfiguration.Load(SessionCoreLayout.MachineStateDirectory);
            merged.AddRange(existing.Instances);
            limit = existing.AgentSessionLimit;
        }
        foreach (var (account, _) in provisioned)
            if (!merged.Any(value => string.Equals(value.Name, account.Name, StringComparison.OrdinalIgnoreCase)))
                merged.Add(new SessionCoreInstanceConfiguration { Name = account.Name, UserName = account.Name, Domain = "." });
        new SessionCoreHostConfiguration { AgentSessionLimit = Math.Min(16, Math.Max(limit, merged.Count)), Instances = [.. merged] }.Save(SessionCoreLayout.MachineStateDirectory);
        return provisioned;
    }

    private static void WriteMachineRegistry()
    {
        using var key = Registry.LocalMachine.CreateSubKey(SessionCoreLayout.RegistryKeyPath, writable: true)
            ?? throw new InvalidOperationException("Could not create the SessionCore machine registry key.");
        key.SetValue("InstallDirectory", SessionCoreLayout.InstallDirectory, RegistryValueKind.String);
        key.SetValue("StateDirectory", SessionCoreLayout.MachineStateDirectory, RegistryValueKind.String);
        key.SetValue("Version", BuildInfo.Version, RegistryValueKind.String);
        key.SetValue("ControlPort", SessionCoreLayout.DefaultControlPort, RegistryValueKind.DWord);
        using var terminalServer = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server", writable: true);
        terminalServer?.SetValue("fSingleSessionPerUser", 1, RegistryValueKind.DWord);
    }

    private static void DeleteMachineRegistry()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\BackDesk", writable: true);
        root?.DeleteSubKeyTree("SessionCore", throwOnMissingSubKey: false);
        if (root is not null && root.SubKeyCount == 0 && root.ValueCount == 0) Registry.LocalMachine.DeleteSubKey(@"SOFTWARE\BackDesk", throwOnMissingSubKey: false);
    }

    private static void WriteServiceSettings(string tokenHash)
    {
        WriteJson(SessionCoreLayout.ServiceSettingsFile, new SessionCoreServiceSettings
        {
            ControlTokenSha256 = tokenHash,
            ControlTokenFile = SessionCoreLayout.UserTokenFile,
            ControlTokenOwnerSid = SessionCoreLayout.UserTokenOwnerSid,
            StateDirectory = SessionCoreLayout.MachineStateDirectory,
            InstallDirectory = SessionCoreLayout.InstallDirectory
        });
    }

    private static void WriteInstallationMetadata(SessionCoreManagedAccount[] accounts)
    {
        WriteJson(SessionCoreLayout.MetadataFile, new SessionCoreInstallation
        {
            Version = BuildInfo.Version,
            InstallDirectory = SessionCoreLayout.InstallDirectory,
            StateDirectory = SessionCoreLayout.MachineStateDirectory,
            ServiceName = SessionCoreLayout.ServiceName,
            ServiceExecutable = SessionCoreLayout.ServiceExecutable,
            TokenFile = SessionCoreLayout.UserTokenFile,
            TokenOwnerSid = SessionCoreLayout.UserTokenOwnerSid,
            ControlEndpoint = SessionCoreLayout.ControlUri.ToString(),
            Accounts = accounts,
            InstalledAt = DateTimeOffset.UtcNow.ToString("O")
        });
    }

    private static void CreateService()
    {
        var binary = '"' + SessionCoreLayout.ServiceExecutable + '"' + " core-service";
        SessionCoreServiceControl.Create(SessionCoreLayout.ServiceName, SessionCoreLayout.ServiceDisplayName, SessionCoreLayout.ServiceDescription, binary);
    }

    private static void StartAndVerifyService()
    {
        SessionCoreServiceControl.Start(SessionCoreLayout.ServiceName, TimeSpan.FromSeconds(20));
        var token = SessionCoreTokens.ReadUserTokenFile(SessionCoreLayout.UserTokenFile) ?? throw new InvalidOperationException("The SessionCore user control token is unreadable.");
        using var client = new HttpClient { BaseAddress = SessionCoreLayout.ControlUri, Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = client.GetAsync("api/status").GetAwaiter().GetResult();
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException("The installed SessionCore control plane did not answer authenticated status.");
    }

    private static void StopServiceBestEffort()
    {
        try { SessionCoreServiceControl.Stop(SessionCoreLayout.ServiceName, TimeSpan.FromSeconds(10)); }
        catch { }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false);
        foreach (var directory in Directory.EnumerateDirectories(source)) CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    }

    private static void RemoveDirectoryIfOwned(string path)
    {
        if (!Directory.Exists(path)) return;
        var full = Path.GetFullPath(path).TrimEnd('\\');
        var install = Path.GetFullPath(SessionCoreLayout.InstallDirectory).TrimEnd('\\');
        var state = Path.GetFullPath(SessionCoreLayout.MachineStateDirectory).TrimEnd('\\');
        if (!full.Equals(install, StringComparison.OrdinalIgnoreCase) && !full.Equals(state, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to remove an unmanaged directory: " + path);
        Directory.Delete(path, recursive: true);
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Paths.Json));
        File.Move(temporary, path, true);
    }
}
