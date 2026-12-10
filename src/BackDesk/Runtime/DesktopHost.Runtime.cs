using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BackDesk.Interop;
using BackDesk.Mcp;
using BackDesk.Runtime;

namespace BackDesk.UI;

internal sealed partial class DesktopHost
{
    private DesktopState _state = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _starting;
    private TaskCompletionSource? _loggedIn;
    private Task<DesktopState>? _startTask;
    private bool _stopping;
    private int _operationHeld;
    private bool _connectAttempted;
    private uint? _childBeforeConnect;
    private int _runtimeDisposed;
    private Stopwatch? _startupClock;
    private string? _lastCaptureError;
    private bool _showSignIn;
    private bool _hasSavedCredentials;
    private string? _credentialNotice;
    private LoginAccount? _loginAccount;
    private ExplorerStartupSuppression? _startupSuppression;
    private CoreAgentClient? _coreClient;
    private CoreAgentMonitor? _monitor;
    private string? _selectedAgentId;
    private string? _viewerAgentId;
    private int _viewerConnectGeneration;
    private bool _viewerTeardown;
    private DateTimeOffset _viewerBackoffUntil = DateTimeOffset.MinValue;
    private string? _desiredViewerAgent;
    private readonly List<RdpControl> _viewerGraveyard = [];
    private System.Windows.Forms.Timer? _viewerDebounce;
    private static string CoreAgentId => CoreAgentClient.EffectiveAgentId();

    private void InitializeRuntime()
    {
        var previous = Paths.Read<DesktopState>(Paths.StateFile);
        _state = _state with { HostPid = Environment.ProcessId, RequiresExplicitStart = previous?.RequiresExplicitStart ?? false };
        var owned = Paths.Read<EnvironmentRecord>(Paths.EnvironmentFile);
        if (owned is not null && Native.ChildId() == owned.ChildSessionId)
            _state = _state with { Phase = "detached", Message = "桌面已保留，可重新连接", ChildSessionId = owned.ChildSessionId, Generation = owned.Generation, InputMethod = owned.InputMethod };
        _ = ServeControlAsync(_lifetime.Token);
        if (CoreBackendSelected()) StartCoreMonitor();
        SetState(_state);
    }

    private void SetState(DesktopState state)
    {
        if (IsDisposed) return;
        _state = state with { HostPid = Environment.ProcessId, ChangedAt = DateTimeOffset.UtcNow };
        try { Paths.Save(Paths.StateFile, _state); } catch (IOException error) { Log.Error("state write", error); }
        SyncUi();
    }

    private void StartCoreMonitor()
    {
        _selectedAgentId ??= CoreAgentId;
        _monitor = new CoreAgentMonitor();
        _monitor.Changed += () =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(OnMonitorChanged); }
            catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { }
        };
        _monitor.Start();
    }

    private void OnMonitorChanged()
    {
        if (IsDisposed || _monitor is null) return;
        var entries = _monitor.Snapshot();
        _sidebar?.UpdateEntries(entries, _monitor.ServiceReachable);
        if (_sidebar is not null && _sidebar.SelectedAgentId != _selectedAgentId)
            _sidebar.SelectedAgentId = _selectedAgentId;
        if (!CoreBackendSelected()) return;
        var entry = entries.FirstOrDefault(value => value.AgentId == _selectedAgentId);
        if (!_monitor.ServiceReachable)
        {
            if (_state.ErrorCode != "core_control_unavailable")
                SetState(_state with { Backend = "core", AgentId = _selectedAgentId, Phase = "error", Message = "SessionCore 服务不可达，可查看诊断。", ErrorCode = "core_control_unavailable", ViewOnly = true });
            return;
        }
        ProjectCoreState(entry);
        UpdateCoreViewer(entry);
    }

    private void ProjectCoreState(CoreAgentMonitor.Entry? entry)
    {
        if (_state.Backend != "core" && _state.Phase == "detached") return;
        if (entry is null || entry.Phase == -1)
        {
            if (_state.Backend == "core" && _state.AgentId == _selectedAgentId && _state.Phase == "stopped") return;
            SetState(new DesktopState
            {
                Backend = "core",
                AgentId = _selectedAgentId,
                HostPid = Environment.ProcessId,
                Message = "Core 桌面未启动",
                RequiresExplicitStart = true,
                Visible = Visible,
                ViewOnly = true
            });
            return;
        }
        var phase = entry.Phase switch
        {
            6 => "ready",
            10 => "stopping",
            11 => "error",
            _ => "starting"
        };
        var message = entry.Phase switch
        {
            6 => "Core 桌面运行中",
            10 => "正在结束 Core 桌面…",
            11 => "Core 桌面启动失败：" + (string.IsNullOrWhiteSpace(entry.Failure) ? "可查看诊断。" : entry.Failure),
            3 => "正在创建 Windows 会话…",
            5 => "正在准备桌面组件…",
            _ => "正在启动 Core 桌面…"
        };
        if (_state.Backend == "core" && _state.AgentId == entry.AgentId && _state.Phase == phase
            && _state.RemoteSessionId == (entry.SessionId is uint cur ? (int?)cur : null)
            && _state.Message == message && Visible == _state.Visible)
            return;
        SetState(_state with
        {
            Backend = "core",
            AgentId = entry.AgentId,
            Phase = phase,
            Message = message,
            ErrorCode = entry.Phase == 11 ? "core_agent_faulted" : null,
            RemoteSessionId = entry.SessionId is uint sid ? (int)sid : null,
            RequiresExplicitStart = false,
            StartupStage = entry.Phase == 6 ? "ready" : null,
            Visible = Visible
        });
    }

    private void UpdateCoreViewer(CoreAgentMonitor.Entry? entry)
    {
        // Viewer switching is the most expensive and fragile operation in the host:
        // mstscax deadlocks the STA thread when torn down mid-negotiation or inside
        // its own callbacks, so rapid selection changes must collapse before acting.
        var wantAgent = entry is { Phase: 6 } ? entry.AgentId : null;
        if (!string.Equals(wantAgent, _desiredViewerAgent, StringComparison.Ordinal))
        {
            _desiredViewerAgent = wantAgent;
            _viewerDebounce ??= new System.Windows.Forms.Timer { Interval = 450 };
            _viewerDebounce.Tick -= ViewerDebounceTick;
            _viewerDebounce.Tick += ViewerDebounceTick;
            _viewerDebounce.Stop();
            _viewerDebounce.Start();
            return;
        }
        if (_viewerDebounce is { Enabled: true }) return;
        ActuateViewerSwitch();
    }

    private void ViewerDebounceTick(object? sender, EventArgs e)
    {
        _viewerDebounce!.Stop();
        ActuateViewerSwitch();
    }

    internal void HandleSidebarAction(string agentId, string action)
    {
        if (action == "start") _ = StartCoreAgentAsync(agentId);
        else if (action == "stop") _ = StopCoreAgentAsync(agentId);
    }

    private async Task StopCoreAgentAsync(string agentId)
    {
        try
        {
            await using var client = CoreAgentClient.TryCreate(agentId);
            if (client is null) return;
            await client.StopAsync(_lifetime.Token);
            Log.Info("core desktop stop requested agent=" + agentId);
        }
        catch (Exception error) when (error is DesktopException or HttpRequestException or IOException)
        {
            Log.Error("core agent stop " + agentId, error);
        }
    }

    private void ActuateViewerSwitch()
    {
        var wantAgent = _desiredViewerAgent;
        bool connected = wantAgent is not null && string.Equals(wantAgent, _viewerAgentId, StringComparison.Ordinal) && _coreRdp is not null;
        if (connected) return;
        if (_coreRdp is not null || _viewerAgentId is not null) TeardownCoreViewer();
        if (wantAgent is null) return;
        if (DateTimeOffset.UtcNow < _viewerBackoffUntil) return;
        _ = ConnectCoreViewerForAsync(wantAgent);
    }

    private async Task ConnectCoreViewerForAsync(string agentId)
    {
        var generation = ++_viewerConnectGeneration;
        try
        {
            await using var client = CoreAgentClient.TryCreate(agentId);
            if (client is null) return;
            await client.StatusAsync(_lifetime.Token);
            var info = client.Connection;
            if (info is null) return;
            if (generation != _viewerConnectGeneration || IsDisposed) return;
            if (!string.Equals(_selectedAgentId, agentId, StringComparison.Ordinal)) return;
            EnsureCoreRdp();
            _coreLoggedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _viewerAgentId = agentId;
            _coreRdp!.ConnectCore(_settings, info);
            Log.Info("core viewer connecting agent=" + agentId);
        }
        catch (Exception error) when (error is DesktopException or HttpRequestException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Error("core viewer connect " + agentId, error);
            _viewerBackoffUntil = DateTimeOffset.UtcNow.AddSeconds(5);
        }
    }

    private void TeardownCoreViewer()
    {
        ReleaseCoreInputLease();
        _viewerConnectGeneration++;
        _viewerAgentId = null;
        if (_coreRdp is null) return;
        var control = _coreRdp;
        _coreRdp = null;
        _viewerTeardown = true;
        try { control.Disconnect(); }
        catch (Exception error) { Log.Error("core viewer disconnect", error); }
        try
        {
            control.Visible = false;
            _viewport.Controls.Remove(control);
        }
        catch (Exception error) { Log.Error("core viewer removal", error); }
        _viewerTeardown = false;
        // Disposal is deferred because synchronous destruction of mstscax during
        // connection negotiation or inside its own event callbacks deadlocks the
        // STA thread; a few seconds let the asynchronous shutdown unwind first.
        _viewerGraveyard.Add(control);
        _ = Task.Delay(2500).ContinueWith(_ =>
        {
            try { BeginInvoke(() => DisposeViewerGraveyard(control)); }
            catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { }
        }, TaskScheduler.Default);
        if (_state.Backend == "core" && !_state.ViewOnly) SetState(_state with { ViewOnly = true });
    }

    private void DisposeViewerGraveyard(RdpControl control)
    {
        if (!_viewerGraveyard.Remove(control)) return;
        try { control.Dispose(); }
        catch (Exception error) { Log.Error("core viewer disposal", error); }
    }

    internal Task<DesktopState> StartDesktopAsync(bool signIn)
    {
        if (CoreBackendSelected())
        {
            Reveal();
            return StartCoreBackendDesktopAsync();
        }
        if (signIn)
        {
            Reveal();
            if (!_stopping && _startTask is not { IsCompleted: false } && _rdp?.LoginCompleted != true)
            {
                RefreshSavedCredentials();
                _showSignIn = true;
                _loginPanel.Remember = _hasSavedCredentials;
                SetState(_state with { Phase = "needs_sign_in", Message = "请输入当前 Windows 账户的密码。", ErrorCode = null, RequiresExplicitStart = true });
                BeginInvoke(_loginPanel.FocusPassword);
            }
            return Task.FromResult(_state);
        }
        return StartWithCredentialsAsync(null);
    }

    private Task<DesktopState> StartWithCredentialsAsync(LoginCredentials? credentials)
    {
        if (_stopping) return Task.FromResult(_state);
        if (_startTask is { IsCompleted: false }) return _startTask;
        var completion = new TaskCompletionSource<DesktopState>(TaskCreationOptions.RunContinuationsAsynchronously);
        _startTask = completion.Task;
        _ = CompleteStartAsync(credentials, completion);
        return _startTask;
    }

    private async Task CompleteStartAsync(LoginCredentials? credentials, TaskCompletionSource<DesktopState> completion)
    {
        try { completion.TrySetResult(await StartCoreAsync(credentials)); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private static bool CoreBackendSelected() => BackendSelection.Load().CoreSelected;

    private CoreAgentClient EnsureCoreClient() => _coreClient ??= CoreAgentClient.TryCreate()
        ?? throw new DesktopException("core_backend_unavailable", "Core 后端未启用。");

    private Task<DesktopState> StartCoreBackendDesktopAsync()
    {
        _ = StartSelectedCoreAgentAsync();
        return Task.FromResult(_state);
    }

    private async Task StartSelectedCoreAgentAsync()
    {
        await StartCoreAgentAsync(_selectedAgentId ?? CoreAgentId);
    }

    private async Task StartCoreAgentAsync(string agentId)
    {
        try
        {
            await using var client = CoreAgentClient.TryCreate(agentId);
            if (client is null) return;
            SetState(_state with { Backend = "core", AgentId = agentId, Phase = "starting", Message = "正在启动 Core 桌面…", ErrorCode = null, RequiresExplicitStart = false, ViewOnly = true });
            await client.StartAsync(_lifetime.Token);
            // Registration returns once the service accepts the request; the monitor
            // projects ignition progress and readiness from the control plane.
        }
        catch (Exception error) when (error is DesktopException or HttpRequestException or IOException)
        {
            Log.Error("core agent start " + agentId, error);
            SetState(_state with { Backend = "core", AgentId = agentId, Phase = "error", Message = error is DesktopException display ? display.Message : "Core 桌面启动失败，可查看诊断。", ErrorCode = error is DesktopException known ? known.Code : "core_start_failed" });
        }
    }

    private async Task<DesktopState> StartCoreAsync(LoginCredentials? credentials)
    {
        string? workerTask = null;
        bool enteredWasSubmitted = false;
        _startupClock = Stopwatch.StartNew();
        _lastCaptureError = null;
        _credentialNotice = null;
        SetState(_state with { StartupAttempt = Guid.NewGuid().ToString("N")[..8], StartupStage = "preflight" });
        Log.Info($"startup {_state.StartupAttempt} requested credentials={(credentials is null ? "automatic" : "entered")} prompt=false");
        _starting?.Dispose();
        _starting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var cancel = _starting.Token;
        try
        {
            if (!Native.ChildSessionsEnabled()) throw new DesktopException("child_sessions_disabled", "请先启用子桌面并重新登录 Windows。");
            await DriverDeployment.VerifyAsync(cancel);
            uint? existing = Native.ChildId();
            var owned = Paths.Read<EnvironmentRecord>(Paths.EnvironmentFile);
            if (existing is not null && (owned is null || owned.ChildSessionId != existing))
                throw new DesktopException("desktop_in_use", "另一个程序正在使用子桌面。");
            if (_state.Ready && existing is uint ready && await Native.ProbeWorkerAsync(ready, DriverDeployment.Executable, cancel) is int live)
                return _state with { WorkerPid = live };
            SetState(_state with { Phase = "starting", Message = "正在准备桌面…", ErrorCode = null, RequiresExplicitStart = false, ViewOnly = true });
            EnsureRdp();
            if (_rdp!.ConnectionState != 1 || !_rdp.LoginCompleted)
            {
                if (_rdp.ConnectionState != 0)
                {
                    _rdp.Disconnect();
                    var disconnect = Stopwatch.StartNew();
                    while (_rdp.ConnectionState != 0 && disconnect.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(100, cancel);
                    if (_rdp.ConnectionState != 0) throw new DesktopException("disconnect_pending", "正在断开旧连接，请稍后重试。");
                }
                var source = await LoginCoordinator.ConnectAsync(ConnectRdpAsync, ReadSavedCredentials, credentials, cancel);
                enteredWasSubmitted = source == LoginSource.Entered;
                Log.Info($"startup {_state.StartupAttempt} authenticated source={source}");
                _rdp.ClearPassword();
            }
            cancel.ThrowIfCancellationRequested();
            TraceStage("windows_session");
            uint child = Native.ChildId() ?? throw new DesktopException("no_child_session", "Windows 尚未建立子桌面。");
            Log.Info($"startup {_state.StartupAttempt} child={child} windowsState={Native.SessionState(child)} rdp={_rdp.ConnectionState} loggedIn={_rdp.LoginCompleted}");
            Native.ValidateChild(child, Native.ChildId(), Paths.ParentSessionId);
            if (!Native.SessionActive(child)) throw new DesktopException("child_not_active", "子桌面尚未完成登录。");
            Native.ValidateChildAccount(child);
            if (enteredWasSubmitted && credentials is not null) PersistAuthenticatedCredentials(credentials);
            credentials?.Dispose();
            _showSignIn = false;
            _loginPanel.ClearPassword();
            string generation = Guid.NewGuid().ToString("N");
            InputMethodPreparation? inputMethod = existing == child ? owned?.InputMethod : null;
            Paths.Save(Paths.EnvironmentFile, new EnvironmentRecord(child, generation, inputMethod));
            SetState(_state with { Phase = "starting_worker", Message = "正在启动运行组件…", ChildSessionId = child, Generation = generation, InputMethod = inputMethod });
            TraceStage("worker");
            int? worker = await Native.ProbeWorkerAsync(child, DriverDeployment.Executable, cancel);
            if (worker is null)
            {
                workerTask = await Task.Run(() => TaskLauncher.Run(Paths.Executable,
                    ["worker", Paths.WorkerSocket, child.ToString(System.Globalization.CultureInfo.InvariantCulture), Paths.ParentSessionId.ToString(System.Globalization.CultureInfo.InvariantCulture)], checked((int)child), "worker"), cancel);
                var waiting = Stopwatch.StartNew();
                while (waiting.Elapsed < TimeSpan.FromSeconds(30) && worker is null)
                {
                    cancel.ThrowIfCancellationRequested();
                    worker = await Native.ProbeWorkerAsync(child, DriverDeployment.Executable, cancel);
                    if (worker is null) await Task.Delay(200, cancel);
                }
                if (worker is null) throw new DesktopException("worker_timeout", "运行组件启动超时，可查看诊断。");
            }
            SetState(_state with { WorkerPid = worker });
            var candidate = _state with { Phase = "ready", Message = _credentialNotice is null ? "运行中" : "运行中 · " + _credentialNotice, ErrorCode = null, RequiresExplicitStart = false, ViewOnly = true };
            TraceStage("cua_transport");
            await using (var probe = await DriverBridge.ConnectAsync(candidate, null, cancel))
            {
                TraceStage("capture");
                await CaptureReadiness.WaitAsync(token => probe.CallAsync("get_desktop_state", new JsonObject(), token),
                    TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(300), cancel, (attempt, detail) =>
                    {
                        _lastCaptureError = detail;
                        Log.Info($"startup {_state.StartupAttempt} captureAttempt={attempt} {(detail is null ? "ready" : "waiting: " + detail)} elapsedMs={_startupClock.ElapsedMilliseconds}");
                    });
            }
            cancel.ThrowIfCancellationRequested();
            if (inputMethod is null)
            {
                TraceStage("input_method");
                SetState(_state with { Message = "正在准备输入法…" });
                inputMethod = _settings.PreferSystemInputMethod
                    ? await ChildInputPreparation.PrepareAsync(child, cancel, initializeDesktop: existing != child)
                    : new InputMethodPreparation("kept_original", "disabled");
                cancel.ThrowIfCancellationRequested();
                Paths.Save(Paths.EnvironmentFile, new EnvironmentRecord(child, generation, inputMethod));
            }
            if (inputMethod.Outcome == "restoration_unconfirmed")
                candidate = candidate with { Message = "运行中 · 输入法准备未确认" };
            _rdp.SetInput(false);
            SetState(candidate with { StartupStage = "ready", InputMethod = inputMethod });
            Log.Info($"desktop ready child={child} worker={worker} generation={generation}");
        }
        catch (OperationCanceledException)
        {
            if (!_stopping)
            {
                _showSignIn = false;
                SetState(_state with { Phase = _rdp?.LoginCompleted == true ? "detached" : "needs_sign_in", Message = "登录已取消，可稍后重试。", ErrorCode = null, RequiresExplicitStart = true });
                if (_rdp?.LoginCompleted != true) try { _rdp?.Disconnect(); } catch (Exception disconnect) { Log.Error("cancelled connection cleanup", disconnect); }
            }
        }
        catch (Exception error)
        {
            Log.Error("desktop startup", error);
            string code = error is DesktopException known ? known.Code : error is TimeoutException ? "startup_timeout" : "startup_failed";
            bool needsSignIn = LoginCoordinator.NeedsSignIn(code, _state.StartupStage, _rdp?.LoginCompleted == true);
            string message = needsSignIn
                ? credentials is null ? "Windows 无法自动登录子桌面，请输入账户密码。" : "登录未完成，请核对账户密码或查看诊断。"
                : error is DesktopException display ? display.Message : error is TimeoutException ? "连接超时，可查看诊断。" : "桌面启动失败，可查看诊断。";
            try
            {
                uint? failedChild = Native.ChildId();
                Paths.Save(Paths.FailureFile, new StartupFailure(DateTimeOffset.UtcNow, _state.StartupAttempt, _state.StartupStage,
                    code, error.GetType().Name, error.HResult, failedChild, failedChild is uint id ? Native.SessionState(id) : null,
                    _rdp?.ConnectionState ?? 0, _rdp?.LoginCompleted ?? false, _lastCaptureError));
            }
            catch (Exception diagnostic) { Log.Error("startup failure record", diagnostic); }
            Log.Warn($"startup {_state.StartupAttempt} failed stage={_state.StartupStage} code={code} elapsedMs={_startupClock.ElapsedMilliseconds}");
            if (!_stopping)
            {
                if (needsSignIn && !_showSignIn) { RefreshSavedCredentials(); _loginPanel.Remember = _hasSavedCredentials; }
                _showSignIn = needsSignIn || credentials is not null && _state.StartupStage == "rdp_login" && _rdp?.LoginCompleted != true;
                SetState(_state with { Phase = needsSignIn ? "needs_sign_in" : code == "child_sessions_disabled" ? "needs_setup" : "error", Message = message, ErrorCode = code, RequiresExplicitStart = true });
                // Keep a completed Windows login while Cua/capture becomes available.
                // Retrying those read-only checks must not require another credential dialog.
                if (_rdp is not { LoginCompleted: true } || _rdp.ConnectionState != 1)
                    try { _rdp?.Disconnect(); } catch (Exception disconnect) { Log.Error("failed connection cleanup", disconnect); }
            }
        }
        finally
        {
            if (_rdp is not null) try { _rdp.ClearPassword(); } catch (Exception clear) { Log.Error("RDP password cleanup", clear); }
            // A cancelled login can have created a desktop before the worker phase.
            // Retain its ownership so the explicit stop path can still release it.
            try { RecordAttemptChild(); } catch (Exception error) { Log.Error("child ownership after connection attempt", error); }
            _connectAttempted = false;
            TaskLauncher.Remove(workerTask);
        }
        return _state;
    }

    private async Task ConnectRdpAsync(LoginCredentials? credentials, CancellationToken cancel)
    {
        if (_rdp!.ConnectionState != 0)
        {
            _rdp.Disconnect();
            var disconnect = Stopwatch.StartNew();
            while (_rdp.ConnectionState != 0 && disconnect.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(100, cancel);
            if (_rdp.ConnectionState != 0) throw new DesktopException("disconnect_pending", "正在断开旧连接，请稍后重试。");
        }
        _loggedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetState(_state with { Phase = "connecting", Message = credentials is null ? "正在连接桌面…" : "正在登录子桌面…" });
        TraceStage("rdp_login");
        _childBeforeConnect = Native.ChildId();
        _connectAttempted = true;
        if (_childBeforeConnect is null)
        {
            _startupSuppression?.Dispose();
            _startupSuppression = _settings.SkipStartupApps ? ExplorerStartupSuppression.Begin(null) : null;
        }
        try
        {
            _rdp.ConnectChild(_settings, credentials);
            await _loggedIn.Task.WaitAsync(TimeSpan.FromSeconds(45), cancel);
        }
        finally { _startupSuppression?.StopWatching(); }
    }

    private void RefreshSavedCredentials()
    {
        try { _hasSavedCredentials = CredentialStore.Contains(Paths.Channel); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or DesktopException)
        { _hasSavedCredentials = false; _credentialNotice = "无法读取已保存的登录信息"; Log.Error("credential status", error); }
    }

    private LoginCredentials? ReadSavedCredentials()
    {
        try { return CredentialStore.Read(_loginAccount ??= LoginAccount.Current(), Paths.Channel); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or DesktopException)
        { _credentialNotice = "已保存的登录信息不可用，请重新输入密码"; Log.Error("credential read", error); return null; }
    }

    private void PersistAuthenticatedCredentials(LoginCredentials credentials)
    {
        try
        {
            if (credentials.Remember) CredentialStore.Save(credentials, Paths.Channel);
            else if (_hasSavedCredentials) CredentialStore.Forget(Paths.Channel);
            _hasSavedCredentials = credentials.Remember;
            _credentialNotice = null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or ArgumentException)
        { _credentialNotice = credentials.Remember ? "未能记住密码" : "未能忘记已保存的密码"; Log.Error("credential persistence", error); }
    }

    private async Task SubmitLoginAsync()
    {
        if (_stopping || _startTask is { IsCompleted: false }) return;
        try
        {
            using var credentials = _loginPanel.TakeCredentials(_loginAccount ??= LoginAccount.Current());
            await StartWithCredentialsAsync(credentials);
        }
        catch (ArgumentException) { _loginPanel.UpdateState(false, "请输入账户密码。"); _loginPanel.FocusPassword(); }
        catch (Exception error)
        { _loginPanel.ClearPassword(); Log.Error("in-app sign in", error); SetState(_state with { Phase = "needs_sign_in", Message = "无法开始登录，请查看诊断。", ErrorCode = "sign_in_unavailable", RequiresExplicitStart = true }); }
    }

    private void CancelSignIn()
    {
        _loginPanel.ClearPassword();
        _showSignIn = false;
        if (_startTask is { IsCompleted: false }) _starting?.Cancel();
        else SetState(_state with { Phase = "needs_sign_in", Message = "登录已取消，可稍后重试。", ErrorCode = null, RequiresExplicitStart = true });
        SyncUi();
    }

    private void TraceStage(string stage)
    {
        SetState(_state with { StartupStage = stage });
        Log.Info($"startup {_state.StartupAttempt} stage={stage} elapsedMs={_startupClock?.ElapsedMilliseconds}");
    }

    private void RecordAttemptChild()
    {
        if (!_connectAttempted || Native.ChildId() is not uint child) return;
        Native.ValidateChild(child, Native.ChildId(), Paths.ParentSessionId);
        if (_childBeforeConnect is uint previous && previous != child)
            throw new DesktopException("child_changed", "子桌面已变化，已停止连接。");
        var record = Paths.Read<EnvironmentRecord>(Paths.EnvironmentFile);
        if (record?.ChildSessionId == child) return;
        string generation = Guid.NewGuid().ToString("N");
        Paths.Save(Paths.EnvironmentFile, new EnvironmentRecord(child, generation));
        SetState(_state with { ChildSessionId = child, Generation = generation });
    }

    private void EnsureRdp()
    {
        if (_rdp is not null) return;
        _rdp = new RdpControl { Dock = DockStyle.None };
        _rdp.RemoteDesktopSizeChanged += LayoutRdp;
        _viewport.Controls.Add(_rdp);
        _rdp.InitializeHandle();
        LayoutRdp();
        _rdp.TransportConnected += () =>
        {
            _startupSuppression?.Observe();
            Log.Info($"startup {_state.StartupAttempt} event=rdp_connected elapsedMs={_startupClock?.ElapsedMilliseconds}");
            try { RecordAttemptChild(); }
            catch (Exception error) { _loggedIn?.TrySetException(error); return; }
            if (!_stopping && _startTask is { IsCompleted: false }) SetState(_state with { Phase = "signing_in", Message = "正在完成 Windows 登录…" });
        };
        _rdp.LoggedIn += () =>
        {
            _startupSuppression?.Observe();
            Log.Info($"startup {_state.StartupAttempt} event=login_complete elapsedMs={_startupClock?.ElapsedMilliseconds}");
            try { RecordAttemptChild(); _loggedIn?.TrySetResult(); }
            catch (Exception error) { _loggedIn?.TrySetException(error); }
        };
        _rdp.Disconnected += code =>
        {
            Log.Warn($"RDP disconnected reason={code}");
            if (_stopping) return;
            if (_startTask is { IsCompleted: false })
                _loggedIn?.TrySetException(new DesktopException(code is 2055 or 1030 ? "sign_in_required" : "rdp_disconnected", $"连接未完成（{code}），可尝试手动登录。"));
            else if (_state.Ready) SetState(_state with { Phase = "detached", Message = "显示连接已断开，应用仍保留", ErrorCode = "rdp_disconnected", ViewOnly = true });
        };
        _rdp.LogonError += code =>
        {
            Log.Warn($"RDP logon code={code}");
            if (code is -2 or -4 or -5 or 3) return;
            _loggedIn?.TrySetException(new DesktopException("sign_in_required", $"Windows 登录未完成（{code}）。"));
        };
        _rdp.FatalError += code => _loggedIn?.TrySetException(new DesktopException("rdp_fatal", $"连接失败（{code}）。"));
        _empty.BringToFront();
    }

    internal async Task<DesktopState> StopDesktopAsync()
    {
        if (_state.Backend == "core" || (_state.ChildSessionId is null && CoreBackendSelected()))
            return await StopCoreBackendSessionAsync();
        if (_stopping) return _state;
        _stopping = true;
        _showSignIn = false;
        _loginPanel.ClearPassword();
        _starting?.Cancel();
        SetState(_state with { Phase = "stopping", Message = "正在结束桌面…", ViewOnly = true, RequiresExplicitStart = true, Generation = Guid.NewGuid().ToString("N") });
        try
        {
            if (_startTask is { IsCompleted: false }) await _startTask;
            _rdp?.SetInput(false);
            var owned = Paths.Read<EnvironmentRecord>(Paths.EnvironmentFile);
            uint? current = Native.ChildId();
            if (owned is not null && current == owned.ChildSessionId)
            {
                Native.ValidateChild(owned.ChildSessionId, current, Paths.ParentSessionId);
                try
                {
                    int? worker = await Native.ProbeWorkerAsync(owned.ChildSessionId, DriverDeployment.Executable, _lifetime.Token);
                    if (worker is not null)
                        await Task.Run(() => Native.StopVerifiedWorker(worker, owned.ChildSessionId, DriverDeployment.Executable));
                }
                catch (Exception error) { Log.Error("worker cleanup; continuing owned session logoff", error); }
                Native.LogoffOwnedChild(owned.ChildSessionId);
                var timer = Stopwatch.StartNew();
                while (Native.SessionExists(owned.ChildSessionId) && timer.Elapsed < TimeSpan.FromSeconds(25)) await Task.Delay(200);
                if (Native.SessionExists(owned.ChildSessionId)) throw new DesktopException("logoff_timeout", "Windows 仍在结束桌面，请稍后检查。");
            }
            _startupSuppression?.Dispose();
            _startupSuppression = null;
            try { _rdp?.Disconnect(); } catch (Exception error) { Log.Error("viewer disconnect after stop", error); }
            if (File.Exists(Paths.EnvironmentFile)) File.Delete(Paths.EnvironmentFile);
            SetState(new DesktopState { HostPid = Environment.ProcessId, Message = "桌面已结束", RequiresExplicitStart = true, Visible = Visible });
            Log.Info("owned desktop stopped");
        }
        catch (Exception error)
        {
            Log.Error("desktop stop", error);
            SetState(_state with { Phase = "error", Message = error is DesktopException display ? display.Message : "桌面未能结束，可查看诊断。", ErrorCode = error is DesktopException known ? known.Code : "stop_failed" });
        }
        finally { _stopping = false; }
        return _state;
    }


    private void DisconnectCoreViewer()
    {
        ReleaseCoreInputLease();
        if (_state.Backend == "core" && !_state.ViewOnly) SetState(_state with { ViewOnly = true });
        if (_coreRdp is not null)
            try { _coreRdp.Disconnect(); } catch (Exception error) { Log.Error("core viewer disconnect", error); }
    }

    private void EnsureCoreRdp()
    {
        if (_coreRdp is not null) return;
        var control = new RdpControl { Dock = DockStyle.None };
        control.RemoteDesktopSizeChanged += LayoutRdp;
        control.LoggedIn += () =>
        {
            Log.Info("core viewer login complete");
            _coreLoggedIn?.TrySetResult();
        };
        control.Disconnected += code =>
        {
            Log.Warn($"core viewer disconnected reason={code}");
            if (_stopping || _viewerTeardown) return;
            if (_coreLoggedIn is { Task.IsCompleted: false })
            {
                _coreConnectFailed = true;
                _coreLoggedIn.TrySetException(new DesktopException(code is 2055 or 1030 ? "core_logon_failed" : "rdp_disconnected", $"Core 画面连接未完成（{code}）。"));
            }
            // Unexpected drop: release bookkeeping so the next monitor tick reconnects,
            // with a short backoff to avoid a tight reconnect storm.
            _viewerBackoffUntil = DateTimeOffset.UtcNow.AddSeconds(2);
            TeardownCoreViewer();
        };
        control.LogonError += code =>
        {
            Log.Warn($"core viewer logon code={code}");
            if (code is -2 or -4 or -5 or 3) return;
            _coreConnectFailed = true;
            _coreLoggedIn?.TrySetException(new DesktopException("core_logon_failed", $"Core 桌面 Windows 登录未完成（{code}）。"));
        };
        control.FatalError += code =>
        {
            _coreConnectFailed = true;
            _coreLoggedIn?.TrySetException(new DesktopException("rdp_fatal", $"连接失败（{code}）。"));
            _viewerBackoffUntil = DateTimeOffset.UtcNow.AddSeconds(5);
        };
        _coreRdp = control;
        _viewport.Controls.Add(control);
        control.InitializeHandle();
        LayoutRdp();
    }

    private async Task<DesktopState> StopCoreBackendSessionAsync()
    {
        if (_stopping) return _state;
        // No-op locally when nothing is active for the selection: the monitor already
        // reflects service truth, so a stopped projection means there is nothing to stop
        // and the control plane must not be touched.
        if (_state.AgentId is null || _state.Phase == "stopped") return _state;
        _stopping = true;
        var agentId = _state.AgentId ?? _selectedAgentId ?? CoreAgentId;
        try
        {
            DisconnectCoreViewer();
            SetState(_state with { Backend = "core", AgentId = agentId, Phase = "stopping", Message = "正在结束 Core 桌面…", ViewOnly = true, RequiresExplicitStart = true });
            await using var client = CoreAgentClient.TryCreate(agentId);
            if (client is null) return _state;
            var current = await client.StatusAsync(_lifetime.Token);
            if (current.AgentId is not null) await client.StopAsync(_lifetime.Token);
            Log.Info("core desktop stop requested agent=" + agentId);
        }
        catch (Exception error) when (error is DesktopException or HttpRequestException or IOException)
        {
            Log.Error("core desktop stop", error);
            SetState(_state with
            {
                Backend = "core",
                AgentId = agentId,
                Phase = "error",
                Message = error is DesktopException display ? display.Message : "Core 桌面未能结束，可查看诊断。",
                ErrorCode = error is DesktopException known ? known.Code : "core_stop_failed"
            });
        }
        finally { _stopping = false; }
        return _state;
    }

    private async Task WatchAsync()
    {
        if (_watching || IsDisposed) return;
        _watching = true;
        try
        {
            if (_state.Ready && _state.ChildSessionId is uint child)
            {
                if (Native.ChildId() != child || !Native.SessionExists(child))
                {
                    _startupSuppression?.Dispose();
                    _startupSuppression = null;
                    SetState(new DesktopState { Message = "桌面已结束", RequiresExplicitStart = true, Visible = Visible });
                }
                else if (await Native.ProbeWorkerAsync(child, DriverDeployment.Executable, _lifetime.Token) is null)
                    SetState(_state with { Phase = "error", Message = "运行组件已停止，可重新启动", ErrorCode = "worker_unavailable", RequiresExplicitStart = true, ViewOnly = true });
            }
            SyncUi();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log.Error("desktop health check", error); }
        finally { _watching = false; }
    }

    private Task<DesktopState> OnUiAsync(Func<Task<DesktopState>> action)
    {
        if (!InvokeRequired) return action();
        var completion = new TaskCompletionSource<DesktopState>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(async () =>
        {
            try { completion.TrySetResult(await action()); }
            catch (Exception error) { completion.TrySetException(error); }
        });
        return completion.Task;
    }

    private async Task ServeControlAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(Paths.ControlPipe, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(cancel); }
            catch (OperationCanceledException) { pipe.Dispose(); break; }
            _ = HandleControlAsync(pipe, cancel);
        }
    }

    private async Task HandleControlAsync(NamedPipeServerStream pipe, CancellationToken cancel)
    {
        bool held = false;
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                string? line = await reader.ReadLineAsync(cancel);
                if (line is null || line.Length > 4096) return;
                var request = JsonNode.Parse(line)!;
                string command = request["command"]?.GetValue<string>() ?? "";
                if (command == "hold")
                {
                    if (!_state.Ready || !_state.ViewOnly || Interlocked.CompareExchange(ref _operationHeld, 1, 0) != 0)
                    {
                        await writer.WriteLineAsync(new JsonObject { ["error"] = new JsonObject { ["code"] = "busy", ["message"] = "The desktop is unavailable or in use. This MVP does not queue requests." } }.ToJsonString());
                        return;
                    }
                    held = true;
                    await writer.WriteLineAsync("{\"ok\":true}");
                    await reader.ReadLineAsync(cancel);
                    return;
                }
                try
                {
                    DesktopState state = command switch
                    {
                    "status" => _state,
                    "start" => await OnUiAsync(() => StartDesktopAsync(false)),
                    "signin" => await OnUiAsync(() => StartDesktopAsync(true)),
                    "stop" => await OnUiAsync(StopDesktopAsync),
                    "show" => await OnUiAsync(() => { Reveal(); return Task.FromResult(_state); }),
                    "hide" => await OnUiAsync(() => { Hide(); UpdateVisibleState(); return Task.FromResult(_state); }),
                    "quit" => await OnUiAsync(async () => { var result = await StopDesktopAsync(); if (result.Phase == "stopped") { _allowClose = true; BeginInvoke(Close); } return result; }),
                    _ => throw new DesktopException("unknown_command", "Unknown desktop command.")
                    };
                    await writer.WriteLineAsync(new JsonObject { ["state"] = JsonSerializer.SerializeToNode(state, Paths.Json) }.ToJsonString());
                }
                catch (DesktopException error)
                {
                    await writer.WriteLineAsync(new JsonObject { ["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message } }.ToJsonString());
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception error) { Log.Error("control request", error); }
            finally { if (held) Interlocked.Exchange(ref _operationHeld, 0); }
        }
    }

    private void DisposeRuntime()
    {
        if (Interlocked.Exchange(ref _runtimeDisposed, 1) != 0) return;
        _lifetime.Cancel();
        _starting?.Cancel();
        _monitor?.Dispose();
        _viewerDebounce?.Stop();
        foreach (var stale in _viewerGraveyard.ToArray())
        {
            try { stale.Dispose(); } catch (Exception error) { Log.Error("viewer graveyard disposal", error); }
        }
        _viewerGraveyard.Clear();
        _startupSuppression?.Dispose();
        _startupSuppression = null;
        DisconnectCoreViewer();
        if (_coreClient is not null)
        {
            try { _coreClient.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5)); }
            catch (Exception error) { Log.Error("core client disposal", error); }
        }
        _starting?.Dispose();
        _lifetime.Dispose();
    }
}
