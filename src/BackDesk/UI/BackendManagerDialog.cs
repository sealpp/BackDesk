using System.Diagnostics;
using BackDesk.Runtime;
using BackDesk.Runtime.SessionCore;

namespace BackDesk.UI;

internal sealed class BackendManagerDialog : Form
{
    private readonly Label _backendValue;
    private readonly Label _backendDetail;
    private readonly Label _coreValue;
    private readonly Label _coreDetail;
    private readonly Label _mediationValue;
    private readonly Label _mediationDetail;
    private readonly TextBox _log;
    private readonly ActionButton _enableChild;
    private readonly ActionButton _quickEnable;
    private readonly ActionButton _installRepair;
    private readonly ActionButton _uninstall;
    private readonly ActionButton _installMediation;
    private readonly ActionButton _restoreMediation;
    private readonly ActionButton _useCore;
    private readonly ActionButton _useChild;
    private readonly ActionButton _rotateToken;
    private readonly ActionButton _refresh;
    private readonly ActionButton _startupItems;
    private readonly ActionButton[] _managedButtons;
    private SessionCoreStatus? _coreStatus;
    private bool _busy;
    private bool _refreshing;

    internal BackendManagerDialog(bool refresh = true)
    {
        Theme.Style(this, "后端与系统管理", new Size(860, 680));
        MinimumSize = new Size(760, 590);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(16),
            BackColor = Theme.Background
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 138));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));

        var cards = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        var backendCard = CreateCard("当前后端", out _backendValue, out _backendDetail);
        var coreCard = CreateCard("SessionCore 服务", out _coreValue, out _coreDetail);
        var mediationCard = CreateCard("ordinary-RDP mediation", out _mediationValue, out _mediationDetail);
        cards.Controls.Add(backendCard, 0, 0);
        cards.Controls.Add(coreCard, 1, 0);
        cards.Controls.Add(mediationCard, 2, 0);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(0, 10, 0, 8),
            Margin = Padding.Empty
        };
        _enableChild = CreateButton(AppIcon.Monitor, "启用子桌面", 118, false, async (_, _) => await EnableChildSessionsAsync());
        _quickEnable = CreateButton(AppIcon.Play, "启用 Core 后端", 150, true, async (_, _) => await QuickEnableCoreAsync());
        _installRepair = CreateButton(AppIcon.Save, "安装 SessionCore", 148, false, async (_, _) => await InstallOrRepairAsync());
        _uninstall = CreateButton(AppIcon.Delete, "卸载 SessionCore", 140, false, async (_, _) => await UninstallAsync());
        _uninstall.Destructive = true;
        _installMediation = CreateButton(AppIcon.Settings, "启用 mediation", 136, false, async (_, _) => await InstallMediationAsync());
        _restoreMediation = CreateButton(AppIcon.Restore, "恢复 mediation", 136, false, async (_, _) => await RestoreMediationAsync());
        _useCore = CreateButton(AppIcon.Config, "切换到 Core", 116, false, async (_, _) => await UseCoreAsync());
        _useChild = CreateButton(AppIcon.Monitor, "切换到 Child", 116, false, async (_, _) => await UseChildAsync());
        _rotateToken = CreateButton(AppIcon.Save, "轮换 Token", 112, false, async (_, _) => await RotateTokenAsync());
        _refresh = CreateButton(AppIcon.Info, "刷新", 82, false, async (_, _) => await RefreshAsync(force: true));
        _startupItems = CreateButton(AppIcon.Config, "Core 启动项", 124, false, (_, _) => OpenStartupItems());
        foreach (var button in new[] { _enableChild, _quickEnable, _installRepair, _uninstall, _installMediation, _restoreMediation, _useCore, _useChild, _rotateToken, _refresh, _startupItems })
            actions.Controls.Add(button);
        _managedButtons = [_enableChild, _quickEnable, _installRepair, _uninstall, _installMediation, _restoreMediation, _useCore, _useChild, _rotateToken, _refresh, _startupItems];

        _log = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = false,
            Font = new Font("Consolas", 9f),
            BackColor = Theme.Surface,
            BorderStyle = BorderStyle.FixedSingle
        };

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 8, 0, 0),
            Margin = Padding.Empty
        };
        var close = CreateButton(AppIcon.Close, "关闭", 82, false, (_, _) => Close());
        var logs = CreateButton(AppIcon.Folder, "日志", 82, false, (_, _) => OpenLogs());
        footer.Controls.Add(close);
        footer.Controls.Add(logs);

        root.Controls.Add(cards, 0, 0);
        root.Controls.Add(actions, 0, 1);
        root.Controls.Add(_log, 0, 2);
        root.Controls.Add(footer, 0, 3);
        Controls.Add(root);

        AppendLog("管理面板已打开。状态检查是只读的；安装、卸载和 mediation 操作会在 Windows 中请求管理员权限。");
        if (refresh) _ = RefreshAsync(force: true);
    }

    private static Panel CreateCard(string title, out Label value, out Label detail)
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Margin = new Padding(0, 0, 10, 0), Padding = new Padding(14, 12, 12, 10) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var heading = Theme.Label(title, 8.5f, Theme.Muted);
        value = Theme.Label("检查中…", 11.5f, Theme.Text);
        value.Font = new Font(value.Font, FontStyle.Bold);
        detail = Theme.Label("", 8.5f, Theme.Muted);
        detail.AutoSize = false;
        detail.Dock = DockStyle.Fill;
        detail.AutoEllipsis = true;
        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(value, 0, 1);
        layout.Controls.Add(detail, 0, 2);
        panel.Controls.Add(layout);
        return panel;
    }

    private static ActionButton CreateButton(AppIcon icon, string text, int width, bool primary, EventHandler clicked)
    {
        var button = new ActionButton(icon, text, clicked, primary) { Margin = new Padding(0, 0, 8, 6) };
        using var graphics = button.CreateGraphics();
        using var font = new Font("Microsoft YaHei UI", 9f);
        var textWidth = TextRenderer.MeasureText(graphics, text, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        button.Width = Math.Max(width, textWidth + (int)Math.Round(48 * button.DeviceDpi / 96f));
        return button;
    }

    private async Task RefreshAsync(bool force = false)
    {
        if (_refreshing || (!force && _busy)) return;
        _refreshing = true;
        try
        {
            var backendTask = Task.Run(() => DuoBackendDiagnostics.InspectAsync(CancellationToken.None));
            var coreTask = Task.Run(() => SessionCoreStatusInspector.InspectAsync(CancellationToken.None));
            await Task.WhenAll(backendTask, coreTask);
            if (IsDisposed) return;
            var backend = backendTask.Result;
            var core = coreTask.Result;
            _coreStatus = core;
            UpdateBackendCard(backend);
            UpdateCoreCard(core);
            UpdateMediationCard(core.TermServiceMediation);
            UpdateActionStates();
        }
        catch (Exception error)
        {
            _backendValue.Text = "检查失败";
            _backendDetail.Text = error.Message;
            AppendLog("状态检查失败：" + error.Message);
        }
        finally { _refreshing = false; }
    }

    private void UpdateBackendCard(DuoBackendDiagnostic backend)
    {
        _backendValue.Text = backend.Backend == "core" ? "Core · ordinary-RDP" : "Child · 低侵入";
        var control = backend.Backend == "core"
            ? backend.ControlAuthenticated == true ? "控制面已认证" : backend.ControlError ?? "控制面未就绪"
            : "默认后端";
        string child;
        try { child = Native.ChildSessionsEnabled() ? "子桌面已启用" : "子桌面未启用"; }
        catch { child = "子桌面状态未知"; }
        _backendDetail.Text = "来源 " + backend.BackendSource + " · " + control + " · " + child;
    }

    private void UpdateCoreCard(SessionCoreStatus core)
    {
        if (!core.Installed)
        {
            _coreValue.Text = "未安装";
            _coreDetail.Text = "需要先安装 SessionCore 服务";
            return;
        }
        var service = core.ServiceState == SessionCoreServiceState.Running ? "服务运行中" : "服务" + core.ServiceState;
        _coreValue.Text = service;
        var control = core.ControlAuthenticated == true ? "控制面已认证" : core.ControlReachable ? "控制面可达但未认证" : core.ControlError ?? "控制面未检查";
        _coreDetail.Text = "PID " + (core.ServicePid?.ToString() ?? "-") + " · " + control;
    }

    private void UpdateMediationCard(TermServiceMediationStatus? mediation)
    {
        if (mediation is null)
        {
            _mediationValue.Text = "不可用";
            _mediationDetail.Text = "安装 SessionCore 后可用";
            return;
        }
        _mediationValue.Text = mediation.Installed ? "已启用" : "未启用";
        var support = mediation.TermsrvSupported ? "当前 termsrv 已验证" : mediation.TermsrvPatchPatternMatched ? "仅模式匹配，未行为验证" : "当前 termsrv 不支持";
        var version = mediation.TermsrvFileVersion?.Split(' ')[0] ?? "未知版本";
        _mediationDetail.Text = version + " · " + support;
    }

    private void UpdateActionStates()
    {
        var installed = _coreStatus?.Installed == true;
        var mediation = _coreStatus?.TermServiceMediation;
        _installRepair.Text = installed ? "修复 SessionCore" : "安装 SessionCore";
        _uninstall.Enabled = !_busy && installed;
        _installMediation.Enabled = !_busy && installed && mediation is not null && !mediation.Installed && mediation.TermsrvSupported && mediation.PayloadPresent;
        _restoreMediation.Enabled = !_busy && mediation?.Installed == true;
        _useCore.Enabled = !_busy && installed;
        _rotateToken.Enabled = !_busy && installed && _coreStatus?.ControlAuthenticated == true;
        foreach (var button in new[] { _enableChild, _quickEnable, _installRepair, _useChild, _refresh })
            button.Enabled = !_busy;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        foreach (var button in _managedButtons) button.Enabled = !busy;
        if (!busy) UpdateActionStates();
    }


    private static Task<SessionCoreStatus> InspectCoreAsync() =>
        Task.Run(() => SessionCoreStatusInspector.InspectAsync(CancellationToken.None));

    private async Task EnableChildSessionsAsync()
    {
        if (_busy) return;
        bool alreadyEnabled;
        try { alreadyEnabled = await Task.Run(Native.ChildSessionsEnabled); }
        catch (Exception error)
        {
            AppendLog("无法读取子桌面功能状态：" + error.Message);
            return;
        }
        if (alreadyEnabled)
        {
            AppendLog("Windows 子桌面功能已启用，无需重复操作。");
            return;
        }
        if (!Confirm("启用 Windows 子桌面", "启用 Child Session 后需要完整注销 Windows 并重新登录才能使用。此操作需要管理员权限。是否继续？")) return;
        SetBusy(true);
        AppendLog("开始启用 Windows 子桌面。请按 Windows 提示批准管理员权限。");
        try
        {
            var exit = await RunEnableChildSessionsAsync();
            if (exit == 0)
            {
                var enabled = await Task.Run(Native.ChildSessionsEnabled);
                AppendLog(enabled ? "Windows 子桌面功能已启用。请保存工作，完整注销 Windows 后重新登录。" : "启用命令已返回，但 Windows 尚未报告子桌面功能可用。");
            }
            else AppendLog(exit == 1223 ? "启用子桌面已取消：未批准管理员权限。" : "启用子桌面返回非零退出码 " + exit + "。");
        }
        catch (Exception error)
        {
            AppendLog("启用子桌面失败：" + error.Message);
        }
        finally
        {
            SetBusy(false);
            await RefreshAsync(force: true);
        }
    }

    private static async Task<int> RunEnableChildSessionsAsync()
    {
        if (SessionCoreInstaller.IsAdministrator)
        {
            Native.EnableChildSessions();
            return 0;
        }
        var start = new ProcessStartInfo
        {
            FileName = Paths.Executable,
            Arguments = "enable",
            Verb = "runas",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process? process;
        try { process = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223) { return 1223; }
        if (process is null) throw new InvalidOperationException("无法启动子桌面启用提权进程。");
        using (process)
        {
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
    }

    private async Task QuickEnableCoreAsync()
    {
        if (_busy) return;
        var text = "启用 Core 后端会按需执行以下操作：\n\n" +
                   "1. 安装或修复 BackDesk SessionCore Windows 服务；\n" +
                   "2. 启用 TermService ordinary-RDP mediation；\n" +
                   "3. 把 BackDesk 默认后端切换为 Core。\n\n" +
                   "安装和 mediation 会请求管理员权限。启用 mediation 时会短暂停止并重启 TermService，可能断开活动 RDP 会话；安全软件也可能提示内存补丁行为。\n\n" +
                   "是否继续？";
        if (!Confirm("启用 Core 后端", text)) return;
        SetBusy(true);
        AppendLog("开始启用 Core 后端。请按 Windows 提示批准管理员权限。");
        try
        {
            var status = await InspectCoreAsync();
            var needsRepair = status.Installed && (status.ServiceState != SessionCoreServiceState.Running || status.ControlAuthenticated != true);
            var restoreBeforeRepair = needsRepair && status.TermServiceMediation?.Installed == true;
            if (restoreBeforeRepair)
            {
                AppendLog("服务状态异常且 mediation 已启用；先恢复 mediation，修复后再重新启用。");
                RequireSuccess(await RunCoreStepAsync(["mediation", "restore"]), "mediation restore");
                status = await InspectCoreAsync();
            }
            if (!status.Installed)
                RequireSuccess(await RunCoreStepAsync(["install"]), "SessionCore install");
            else if (needsRepair)
                RequireSuccess(await RunCoreStepAsync(["repair"]), "SessionCore repair");
            else
                AppendLog("SessionCore 已安装且控制面可用，跳过安装/修复。");

            status = await InspectCoreAsync();
            if (status.TermServiceMediation?.Installed != true)
            {
                var precheck = await Task.Run(TermServiceMediationManager.Evaluate);
                if (!precheck.CanInstall)
                    throw new InvalidOperationException("mediation 预检未通过：" + string.Join("；", precheck.BlockingReasons));
                RequireSuccess(await RunCoreStepAsync(["mediation", "install"]), "mediation install");
            }
            else AppendLog("mediation 已启用，跳过安装。");

            RequireSuccess(await RunBackendStepAsync(["configure-core"]), "backend configure-core");
            AppendLog("Core 后端已启用。现在可以在主界面启动桌面，或把 MCP 配置复制到 AI 客户端。");
        }
        catch (Exception error)
        {
            AppendLog("启用 Core 后端未完成：" + error.Message);
        }
        finally
        {
            SetBusy(false);
            await RefreshAsync(force: true);
        }
    }

    private async Task InstallOrRepairAsync()
    {
        if (_busy) return;
        var status = await InspectCoreAsync();
        if (status.Installed && status.TermServiceMediation?.Installed == true)
        {
            AppendLog("mediation 正在使用当前 payload；请先恢复 mediation，再修复 SessionCore。");
            return;
        }
        var operation = status.Installed ? "repair" : "install";
        var prompt = status.Installed
            ? "修复会用当前便携包替换 SessionCore 安装目录，保留账户、token 和机器状态。服务会短暂停止。是否继续？"
            : "安装会创建 BackDesk SessionCore 服务、两个受管本地账户、机器状态目录和本地控制 token。需要管理员权限。是否继续？";
        if (!Confirm(status.Installed ? "修复 SessionCore" : "安装 SessionCore", prompt)) return;
        await RunManagedOperationAsync(status.Installed ? "修复 SessionCore" : "安装 SessionCore", () => RunCoreStepAsync([operation]));
    }

    private async Task UninstallAsync()
    {
        if (_busy) return;
        var text = "卸载会停止并删除 SessionCore 服务、受管账户、安装目录和机器状态。若 mediation 仍启用，会先恢复原始 termsrv.dll。此操作需要管理员权限。\n\n是否继续？";
        if (!Confirm("卸载 SessionCore", text)) return;
        await RunManagedOperationAsync("卸载 SessionCore", () => RunCoreStepAsync(["uninstall"]));
    }

    private async Task InstallMediationAsync()
    {
        if (_busy) return;
        var precheck = await Task.Run(TermServiceMediationManager.Evaluate);
        if (!precheck.CanInstall)
        {
            var reasons = string.Join("\n", precheck.BlockingReasons);
            AppendLog("mediation 预检未通过：" + reasons);
            MessageBox.Show(this, "当前系统不能安全启用 mediation：\n\n" + reasons, "mediation 预检", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var warnings = precheck.Warnings.Length == 0 ? "" : "\n\n注意：\n" + string.Join("\n", precheck.Warnings);
        if (!Confirm("启用 ordinary-RDP mediation", "启用后会替换 TermService 的 ServiceDll，并在服务进程内应用 ordinary-RDP patch。操作会短暂停止并重启 TermService，可能断开活动 RDP 会话。原始值会记录，失败时事务回滚。" + warnings + "\n\n是否继续？")) return;
        await RunManagedOperationAsync("启用 mediation", () => RunCoreStepAsync(["mediation", "install"]));
    }

    private async Task RestoreMediationAsync()
    {
        if (_busy) return;
        if (!Confirm("恢复 ordinary-RDP mediation", "恢复会把 TermService ServiceDll 还原为原始 termsrv.dll，并短暂重启 TermService。ordinary-RDP 独立桌面功能将不可用。是否继续？")) return;
        await RunManagedOperationAsync("恢复 mediation", () => RunCoreStepAsync(["mediation", "restore"]));
    }

    private async Task UseCoreAsync()
    {
        if (_busy) return;
        await RunManagedOperationAsync("切换到 Core 后端", () => RunBackendStepAsync(["configure-core"]));
    }

    private async Task UseChildAsync()
    {
        if (_busy) return;
        if (_coreStatus?.TermServiceMediation?.Installed == true)
            AppendLog("提示：切换回 Child 不会自动恢复 mediation；如不再需要 ordinary-RDP，请单独执行“恢复 mediation”。");
        await RunManagedOperationAsync("切换到 Child 后端", () => RunBackendStepAsync(["use", "child"]));
    }

    private async Task RotateTokenAsync()
    {
        if (_busy) return;
        await RunManagedOperationAsync("轮换控制 Token", () => RunCoreStepAsync(["rotate-token"]));
    }

    private async Task RunManagedOperationAsync(string name, Func<Task<int>> operation)
    {
        SetBusy(true);
        AppendLog("开始" + name + "。");
        try
        {
            var exit = await operation();
            AppendLog(exit == 0 ? name + "完成。" : exit == 1223 ? name + "已取消：未批准管理员权限。" : name + "返回非零退出码 " + exit + "。");
        }
        catch (Exception error)
        {
            AppendLog(name + "失败：" + error.Message);
        }
        finally
        {
            SetBusy(false);
            await RefreshAsync(force: true);
        }
    }

    private async Task<int> RunCoreStepAsync(string[] arguments)
    {
        var writer = new StringWriter();
        var exit = await Task.Run(() => CoreCommand.RunAsync(arguments, writer, CancellationToken.None));
        LogCommandOutput(writer.ToString());
        return exit;
    }

    private async Task<int> RunBackendStepAsync(string[] arguments)
    {
        var writer = new StringWriter();
        var exit = await Task.Run(() => BackendCommand.RunAsync(arguments, writer, CancellationToken.None));
        LogCommandOutput(writer.ToString());
        return exit;
    }

    private void LogCommandOutput(string output)
    {
        var compact = output.Trim();
        if (compact.Length == 0) return;
        if (compact.Length > 1200) compact = "…" + compact[^1200..];
        AppendLog("命令输出：" + compact.Replace("\r", "").Replace("\n", " | "));
        BackDesk.Runtime.Log.Info("backend manager command output: " + compact);
    }

    private void AppendLog(string message)
    {
        if (IsDisposed || _log.IsDisposed) return;
        _log.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message + Environment.NewLine);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            AppendLog("操作仍在进行；请等待完成后再关闭管理面板。");
            return;
        }
        base.OnFormClosing(e);
    }

    private static void RequireSuccess(int exitCode, string operation)
    {
        if (exitCode == 1223) throw new InvalidOperationException(operation + " 已取消：未批准管理员权限。");
        if (exitCode != 0) throw new InvalidOperationException(operation + " 返回退出码 " + exitCode);
    }

    private bool Confirm(string title, string text) =>
        MessageBox.Show(this, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void OpenStartupItems()
    {
        using var dialog = new SessionCoreStartupItemsDialog();
        dialog.ShowDialog(this);
    }

    private void OpenLogs()
    {
        Directory.CreateDirectory(Paths.StateDirectory);
        Process.Start(new ProcessStartInfo("explorer.exe", "\"" + Paths.StateDirectory + "\"") { UseShellExecute = true });
    }
}
