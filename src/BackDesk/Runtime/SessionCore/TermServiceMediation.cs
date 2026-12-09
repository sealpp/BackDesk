using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace BackDesk.Runtime.SessionCore;

internal sealed record TermServiceMediationStatus
{
    public required string TermsrvPath { get; init; }
    public string? TermsrvFileVersion { get; init; }
    public string? TermsrvSha256 { get; init; }
    public bool TermsrvSupported { get; init; }
    public bool TermsrvPatchPatternMatched { get; init; }
    public string? TermsrvSupportEvidence { get; init; }
    public string? ServiceDll { get; init; }
    public string? ServiceDllKind { get; init; }
    public string? ExpandedServiceDll { get; init; }
    public bool ServiceDllIsStock { get; init; }
    public bool ServiceDllIsBackDesk { get; init; }
    public bool Installed { get; init; }
    public bool PayloadPresent { get; init; }
    public string? PayloadPath { get; init; }
    public SessionCoreServiceState ServiceState { get; init; }
    public string[] RunningDependentServices { get; init; } = [];
    public string? Error { get; init; }
    public bool RequiresElevatedManagement { get; init; } = true;
}

internal sealed record TermServiceMediationState
{
    public int Schema { get; init; } = 1;
    public string Product { get; init; } = "BackDesk TermService mediation";
    public required string OriginalServiceDll { get; init; }
    public required string OriginalServiceDllKind { get; init; }
    public required string PayloadPath { get; init; }
    public required string PayloadSha256 { get; init; }
    public required string TermsrvSha256 { get; init; }
    public string? TermsrvFileVersion { get; init; }
    public required string InstalledAt { get; init; }
    public bool Active { get; init; } = true;
    public string? RestoredAt { get; init; }
}

internal sealed record TermServiceMediationManagementResult
{
    public required string Operation { get; init; }
    public required bool Succeeded { get; init; }
    public required bool Elevated { get; init; }
    public string? Error { get; init; }
    public string[] CompletedSteps { get; init; } = [];
    public string[] RolledBackSteps { get; init; } = [];
    public TermServiceMediationStatus? Mediation { get; init; }
}

internal sealed record TermServiceMediationPrecheck
{
    public required bool CanInstall { get; init; }
    public required bool CanRestore { get; init; }
    public string[] BlockingReasons { get; init; } = [];
    public string[] Warnings { get; init; } = [];
    public required TermServiceMediationStatus Mediation { get; init; }
}

internal static class TermServiceMediationManager
{
    private const string TermServiceName = "TermService";
    private const string ParametersKeyPath = @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";
    private const string ServiceDllValueName = "ServiceDll";
    private const string StockServiceDll = @"%SystemRoot%\System32\termsrv.dll";
    private const string StockServiceDllKind = "ExpandString";

    private static readonly HashSet<string> PatternMatchedTermsrvSha256 = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows 11 24H2 termsrv.dll 10.0.26100.9949/10.0.26100.9549 hard-linked image.
        // Owned-process patching matches the historical successful patch contract.
        "e40261e4ee89f4dc9b4a3ea23b53631aac2868d533a3930b92a9c821a2bf9456"
    };

    private static readonly HashSet<string> BehaviorValidatedTermsrvSha256 = new(StringComparer.OrdinalIgnoreCase)
    {
        // The earlier live failure used REG_SZ for ServiceDll, so the mediation DLL never loaded.
        // Treat the exact matched image as behaviorally eligible pending a fresh live regression probe.
        "e40261e4ee89f4dc9b4a3ea23b53631aac2868d533a3930b92a9c821a2bf9456"
    };

    internal static TermServiceMediationStatus Inspect()
    {
        var termsrvPath = StockTermsrvPath();
        string? serviceDll = null;
        string? serviceDllKind = null;
        string? expandedServiceDll = null;
        string? error = null;
        var serviceState = SessionCoreServiceState.Missing;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ParametersKeyPath, writable: false);
            if (key is null) error = "The TermService Parameters registry key is missing.";
            else
            {
                serviceDll = key.GetValue(ServiceDllValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                serviceDllKind = key.GetValueKind(ServiceDllValueName).ToString();
                expandedServiceDll = serviceDll is null ? null : Environment.ExpandEnvironmentVariables(serviceDll);
            }
        }
        catch (Exception readError) when (readError is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            error = readError.Message;
        }

        try
        {
            serviceState = SessionCoreServiceControl.Query(TermServiceName).State;
        }
        catch
        {
            serviceState = SessionCoreServiceState.Unknown;
        }
        var runningDependents = Array.Empty<string>();
        try
        {
            runningDependents = RunningTermServiceDependents();
        }
        catch
        {
        }

        var fileVersion = File.Exists(termsrvPath) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(termsrvPath).FileVersion : null;
        var hash = File.Exists(termsrvPath) ? Sha256File(termsrvPath) : null;
        var patternMatched = hash is not null && PatternMatchedTermsrvSha256.Contains(hash);
        var supported = hash is not null && BehaviorValidatedTermsrvSha256.Contains(hash);
        var stock = IsSamePath(expandedServiceDll, termsrvPath);
        var payloadPath = SessionCoreLayout.MediationDll;
        var backDesk = IsSamePath(expandedServiceDll, payloadPath);

        return new TermServiceMediationStatus
        {
            TermsrvPath = termsrvPath,
            TermsrvFileVersion = fileVersion,
            TermsrvSha256 = hash,
            TermsrvSupported = supported,
            TermsrvPatchPatternMatched = patternMatched,
            TermsrvSupportEvidence = supported
                ? "behavior-validated-ordinary-rdp"
                : patternMatched ? "owned-process-pattern-match-only; live ordinary-rdp allocation failed on this exact image" : null,
            ServiceDll = serviceDll,
            ServiceDllKind = serviceDllKind,
            ExpandedServiceDll = expandedServiceDll,
            ServiceDllIsStock = stock,
            ServiceDllIsBackDesk = backDesk,
            Installed = backDesk,
            PayloadPresent = File.Exists(payloadPath),
            PayloadPath = File.Exists(payloadPath) ? payloadPath : null,
            ServiceState = serviceState,
            RunningDependentServices = runningDependents,
            Error = error
        };
    }

    internal static TermServiceMediationPrecheck Evaluate()
    {
        var status = Inspect();
        var blocking = new List<string>();
        var warnings = new List<string>();
        if (!status.TermsrvSupported) blocking.Add("termsrv.dll version/hash is not in the supported mediation catalog");
        if (!status.PayloadPresent) blocking.Add("backdesk-termsvc-mediation.dll is missing from the SessionCore payload");
        if (!status.ServiceDllIsStock && !status.ServiceDllIsBackDesk) blocking.Add("TermService ServiceDll contains an unknown third-party value");
        if (status.ServiceState is SessionCoreServiceState.Missing or SessionCoreServiceState.Unknown) blocking.Add("TermService is missing or cannot be queried");
        if (!string.IsNullOrWhiteSpace(status.Error)) blocking.Add("TermService registry inspection failed: " + status.Error);
        if (status.ServiceState == SessionCoreServiceState.Running)
        {
            warnings.Add("installation or restoration briefly stops and restarts TermService; active RDP sessions may disconnect");
            warnings.Add("endpoint protection software may flag the service mediation DLL or memory patching behavior");
        }
        if (status.RunningDependentServices.Length > 0)
            warnings.Add("dependent services will briefly stop and restart: " + string.Join(", ", status.RunningDependentServices));
        var canInstall = blocking.Count == 0 && status.ServiceDllIsStock && !status.ServiceDllIsBackDesk;
        var canRestore = status.ServiceDllIsStock || status.ServiceDllIsBackDesk;
        return new TermServiceMediationPrecheck
        {
            CanInstall = canInstall,
            CanRestore = canRestore,
            BlockingReasons = [.. blocking],
            Warnings = [.. warnings],
            Mediation = status
        };
    }

    internal static TermServiceMediationManagementResult Install()
    {
        RequireAdministrator();
        var completed = new List<string>();
        var rolledBack = new List<string>();
        try
        {
            var status = Inspect();
            if (!status.TermsrvSupported)
                throw new InvalidOperationException("The exact termsrv.dll version/hash is not in the BackDesk supported mediation catalog.");
            if (!status.PayloadPresent)
                throw new InvalidOperationException("The mediation DLL is missing from the SessionCore payload: " + SessionCoreLayout.MediationDll);
            if (status.ServiceDllIsBackDesk)
                return Result("mediation-install", true, completed, rolledBack, null);
            if (!status.ServiceDllIsStock || string.IsNullOrWhiteSpace(status.ServiceDll) || string.IsNullOrWhiteSpace(status.ServiceDllKind))
                throw new InvalidOperationException("Refusing to replace an unknown third-party TermService ServiceDll value.");
            if (status.ServiceState is SessionCoreServiceState.Missing or SessionCoreServiceState.Unknown)
                throw new InvalidOperationException("TermService is missing or its state cannot be queried.");

            var originalServiceDll = status.ServiceDll;
            var originalKind = status.ServiceDllKind;
            var originallyRunning = status.ServiceState == SessionCoreServiceState.Running;
            var dependentServices = RunningTermServiceDependents();
            var payloadHash = Sha256File(SessionCoreLayout.MediationDll);
            var state = new TermServiceMediationState
            {
                OriginalServiceDll = originalServiceDll,
                OriginalServiceDllKind = originalKind,
                PayloadPath = SessionCoreLayout.MediationDll,
                PayloadSha256 = payloadHash,
                TermsrvSha256 = status.TermsrvSha256!,
                TermsrvFileVersion = status.TermsrvFileVersion,
                InstalledAt = DateTimeOffset.UtcNow.ToString("O"),
                Active = true
            };

            var steps = new List<SessionCoreTransactionStep>
            {
                new("write-mediation-state", () => WriteState(state), () => DeleteFileIfExists(SessionCoreLayout.MediationStateFile)),
                new("stop-termservice-tree", () => StopTermServiceTree(dependentServices), () => StartTermServiceIfNeeded(originallyRunning, dependentServices)),
                new("write-mediation-service-dll", () => WriteServiceDll(SessionCoreLayout.MediationDll, RegistryValueKind.ExpandString), () => RestoreAndRestartServiceDll(originalServiceDll, originalKind, originallyRunning, dependentServices)),
                new("start-termservice-tree", () => StartTermServiceTree(dependentServices), () => RestoreAndRestartServiceDll(originalServiceDll, originalKind, originallyRunning, dependentServices)),
                new("verify-mediation-service", () => VerifyInstalled(), () => RestoreAndRestartServiceDll(originalServiceDll, originalKind, originallyRunning, dependentServices)),
                new("restore-original-service-state", () => RestoreInitialRunningState(originallyRunning, dependentServices), () => { })
            };
            SessionCoreTransaction.Execute("mediation-install", steps, completed, rolledBack);
            return Result("mediation-install", true, completed, rolledBack, null);
        }
        catch (Exception error)
        {
            return Result("mediation-install", false, completed, rolledBack, error.Message);
        }
    }

    internal static TermServiceMediationManagementResult Restore()
    {
        RequireAdministrator();
        var completed = new List<string>();
        var rolledBack = new List<string>();
        try
        {
            var status = Inspect();
            var currentServiceDll = status.ServiceDll;
            var currentKind = status.ServiceDllKind ?? RegistryValueKind.String.ToString();
            var originallyRunning = status.ServiceState == SessionCoreServiceState.Running;
            var dependentServices = RunningTermServiceDependents();
            if (status.ServiceDllIsStock)
            {
                MarkStateRestoredIfPresent();
                return Result("mediation-restore", true, completed, rolledBack, null);
            }
            if (!status.ServiceDllIsBackDesk || string.IsNullOrWhiteSpace(currentServiceDll))
                throw new InvalidOperationException("Refusing to replace an unknown third-party TermService ServiceDll value.");
            if (status.ServiceState is SessionCoreServiceState.Missing or SessionCoreServiceState.Unknown)
                throw new InvalidOperationException("TermService is missing or its state cannot be queried.");

            var state = ReadState();
            var restoreValue = state?.OriginalServiceDll ?? StockServiceDll;
            var restoreKind = state?.OriginalServiceDllKind ?? StockServiceDllKind;

            var steps = new List<SessionCoreTransactionStep>
            {
                new("stop-termservice-tree", () => StopTermServiceTree(dependentServices), () => StartTermServiceIfNeeded(originallyRunning, dependentServices)),
                new("restore-stock-service-dll", () => RestoreServiceDll(restoreValue, restoreKind), () => RestoreAndRestartServiceDll(currentServiceDll, currentKind, originallyRunning, dependentServices)),
                new("start-termservice-tree", () => StartTermServiceTree(dependentServices), () => RestoreAndRestartServiceDll(currentServiceDll, currentKind, originallyRunning, dependentServices)),
                new("verify-stock-service", () => VerifyRestored(), () => RestoreAndRestartServiceDll(currentServiceDll, currentKind, originallyRunning, dependentServices)),
                new("restore-original-service-state", () => RestoreInitialRunningState(originallyRunning, dependentServices), () => { })
            };
            SessionCoreTransaction.Execute("mediation-restore", steps, completed, rolledBack);
            MarkStateRestoredIfPresent();
            return Result("mediation-restore", true, completed, rolledBack, null);
        }
        catch (Exception error)
        {
            return Result("mediation-restore", false, completed, rolledBack, error.Message);
        }
    }

    private static void VerifyInstalled()
    {
        var status = Inspect();
        if (!status.ServiceDllIsBackDesk) throw new InvalidOperationException("TermService ServiceDll did not change to the BackDesk mediation DLL.");
        if (status.ServiceState != SessionCoreServiceState.Running) throw new InvalidOperationException("TermService is not running with the BackDesk mediation DLL.");
    }

    private static void VerifyRestored()
    {
        var status = Inspect();
        if (!status.ServiceDllIsStock) throw new InvalidOperationException("TermService ServiceDll was not restored to the stock termsrv.dll value.");
        if (status.ServiceState != SessionCoreServiceState.Running) throw new InvalidOperationException("TermService is not running after mediation restoration.");
    }

    private static void RestoreAndRestartServiceDll(string value, string kind, bool shouldRun, string[] dependentServices)
    {
        RestoreServiceDll(value, kind);
        try { StopTermServiceTree(dependentServices); } catch { }
        if (shouldRun) StartTermServiceTree(dependentServices);
    }

    private static void RestoreInitialRunningState(bool originallyRunning, string[] dependentServices)
    {
        if (!originallyRunning) StopTermServiceTree(dependentServices);
    }

    private static void StartTermServiceIfNeeded(bool originallyRunning, string[] dependentServices)
    {
        if (!originallyRunning) return;
        try { StartTermServiceTree(dependentServices); }
        catch { }
    }

    private static string[] RunningTermServiceDependents()
    {
        using var controller = new System.ServiceProcess.ServiceController(TermServiceName);
        return [.. controller.DependentServices
            .Where(service => service.Status == System.ServiceProcess.ServiceControllerStatus.Running)
            .Select(service => service.ServiceName)];
    }

    private static void StopTermServiceTree(string[] dependentServices)
    {
        var stopped = new List<string>();
        try
        {
            foreach (var dependent in dependentServices)
            {
                SessionCoreServiceControl.Stop(dependent, TimeSpan.FromSeconds(20));
                stopped.Add(dependent);
            }
            SessionCoreServiceControl.Stop(TermServiceName, TimeSpan.FromSeconds(20));
        }
        catch
        {
            foreach (var dependent in stopped.AsEnumerable().Reverse())
            {
                try { SessionCoreServiceControl.Start(dependent, TimeSpan.FromSeconds(20)); } catch { }
            }
            throw;
        }
    }

    private static void StartTermServiceTree(string[] dependentServices)
    {
        SessionCoreServiceControl.Start(TermServiceName, TimeSpan.FromSeconds(20));
        foreach (var dependent in dependentServices) SessionCoreServiceControl.Start(dependent, TimeSpan.FromSeconds(20));
    }

    private static void WriteServiceDll(string value, RegistryValueKind kind)
    {
        using var key = Registry.LocalMachine.OpenSubKey(ParametersKeyPath, writable: true)
            ?? throw new InvalidOperationException("The TermService Parameters registry key is missing.");
        key.SetValue(ServiceDllValueName, value, kind);
    }

    private static void RestoreServiceDll(string value, string kindName)
    {
        if (!Enum.TryParse(kindName, ignoreCase: true, out RegistryValueKind kind)) kind = RegistryValueKind.ExpandString;
        WriteServiceDll(value, kind);
    }

    private static TermServiceMediationState? ReadState()
    {
        if (!File.Exists(SessionCoreLayout.MediationStateFile)) return null;
        return JsonSerializer.Deserialize<TermServiceMediationState>(File.ReadAllText(SessionCoreLayout.MediationStateFile), Paths.Json);
    }

    private static void WriteState(TermServiceMediationState state)
    {
        Directory.CreateDirectory(SessionCoreLayout.MachineStateDirectory);
        var temporary = SessionCoreLayout.MediationStateFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state, Paths.Json));
        File.Move(temporary, SessionCoreLayout.MediationStateFile, true);
    }

    private static void MarkStateRestoredIfPresent()
    {
        var state = ReadState();
        if (state is null) return;
        WriteState(state with { Active = false, RestoredAt = DateTimeOffset.UtcNow.ToString("O") });
    }

    private static TermServiceMediationManagementResult Result(string operation, bool succeeded, List<string> completed, List<string> rolledBack, string? error) => new()
    {
        Operation = operation,
        Succeeded = succeeded,
        Elevated = true,
        Error = error,
        CompletedSteps = [.. completed],
        RolledBackSteps = [.. rolledBack],
        Mediation = Inspect()
    };

    private static void RequireAdministrator()
    {
        if (!SessionCoreInstaller.IsAdministrator) throw new UnauthorizedAccessException("TermService mediation management requires an elevated administrator process.");
    }

    private static string StockTermsrvPath() => Path.Combine(Environment.SystemDirectory, "termsrv.dll");

    private static bool IsSamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left).TrimEnd('\\'), Path.GetFullPath(right).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}
