using System.Diagnostics;
using BackDesk.Runtime;
using BackDesk.Runtime.SessionCore;

namespace BackDesk.UI;

internal sealed class BackendManagerDialog : Form
{
    private readonly RoundedCardPanel _backendCard;
    private readonly StatusPill _backendPill;
    private readonly Label _backendValue;
    private readonly Label _backendDetail;

    private readonly RoundedCardPanel _coreCard;
    private readonly StatusPill _corePill;
    private readonly Label _coreValue;
    private readonly Label _coreDetail;

    private readonly RoundedCardPanel _mediationCard;
    private readonly StatusPill _mediationPill;
    private readonly Label _mediationValue;
    private readonly Label _mediationDetail;

    private readonly StatusPill _busyPill = new() { Visible = false, Margin = new Padding(0, 4, 10, 0) };
    private readonly TextBox _log;
    private readonly ActionButton _copyLog;
    private readonly System.Windows.Forms.Timer _copyLogTimer = new() { Interval = 2000 };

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
    private readonly ToolTip _tips = new() { InitialDelay = 300, AutoPopDelay = 4000 };
    private SessionCoreStatus? _coreStatus;
    private bool _busy;
    private bool _refreshing;

    internal BackendManagerDialog(bool refresh = true)
    {
        SuspendLayout();
        Theme.Style(this, "后端与系统管理", new Size(960, 760), Theme.Background);
        MinimumSize = new Size(840, 640);
        StartPosition = FormStartPosition.CenterParent;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(20, 16, 20, 16),
            BackColor = Theme.Background
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 132));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Header row
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 14) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var titleStack = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        var title = Theme.Label("后端与系统管理", 12.5f, Theme.Text, FontStyle.Bold);
        var subtitle = Theme.Label("查看当前桌面后端与本地服务状态；仅安装、卸载与系统支持变更会请求 Windows 管理员确认。", 8.5f, Theme.TextSecondary);
        subtitle.Margin = new Padding(0, 3, 0, 0);
        titleStack.Controls.Add(title, 0, 0);
        titleStack.Controls.Add(subtitle, 0, 1);

        var headerRight = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
        _busyPill.ApplyTone("正在执行操作…", Theme.Blue, Theme.BlueSoft, Theme.BlueBorder, Theme.Blue);
        _refresh = CreateButton(AppIcon.Refresh, "", 34, false, async (_, _) => await RefreshAsync(force: true));
        _refresh.Margin = Padding.Empty;
        _refresh.AccessibleName = "刷新";
        _tips.SetToolTip(_refresh, "刷新后端与服务状态");
        headerRight.Controls.Add(_busyPill);
        headerRight.Controls.Add(_refresh);

        header.Controls.Add(titleStack, 0, 0);
        header.Controls.Add(headerRight, 1, 0);

        // Status Overview Cards (3 columns)
        var cards = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 12) };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.4f));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));

        _backendCard = CreateStatusCard("当前后端", out _backendPill, out _backendValue, out _backendDetail, new Padding(0, 0, 10, 0));
        _coreCard = CreateStatusCard("SessionCore 服务", out _corePill, out _coreValue, out _coreDetail, new Padding(0, 0, 10, 0));
        _mediationCard = CreateStatusCard("Core 系统支持", out _mediationPill, out _mediationValue, out _mediationDetail, Padding.Empty);
        cards.Controls.Add(_backendCard, 0, 0);
        cards.Controls.Add(_coreCard, 1, 0);
        cards.Controls.Add(_mediationCard, 2, 0);

        // Quick Actions Card
        var quickCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            AccentColor = Theme.Blue,
            AccentTop = false,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10)
        };
        var quickLayout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Margin = new Padding(4, 0, 0, 0) };
        quickLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        quickLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        quickLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var quickHeading = Theme.Label("快速配置与后端切换", 9.25f, Theme.Text, FontStyle.Bold);
        quickHeading.Margin = new Padding(0, 0, 0, 8);
        var quickRow = new FlowLayoutPanel { Anchor = AnchorStyles.Left, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty };

        _quickEnable = CreateButton(AppIcon.Play, "启用 Core 后端", 148, true, async (_, _) => await QuickEnableCoreAsync());
        _enableChild = CreateButton(AppIcon.Monitor, "启用子桌面", 122, false, async (_, _) => await EnableChildSessionsAsync());
        var quickSep = new Panel { Size = new Size(1, 22), BackColor = Theme.Border, Margin = new Padding(4, 5, 12, 0) };
        _useCore = CreateButton(AppIcon.None, "切换到 Core", 112, false, async (_, _) => await UseCoreAsync());
        _useChild = CreateButton(AppIcon.None, "切换到 Child", 112, false, async (_, _) => await UseChildAsync());
        quickRow.Controls.AddRange([_quickEnable, _enableChild, quickSep, _useCore, _useChild]);
        quickLayout.Controls.Add(quickHeading, 0, 0);
        quickLayout.Controls.Add(quickRow, 0, 1);
        quickCard.Controls.Add(quickLayout);

        // Advanced Maintenance Card
        var advCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            Padding = new Padding(16, 12, 16, 8),
            Margin = new Padding(0, 0, 0, 12)
        };
        var advLayout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
        advLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86));
        advLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        advLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        advLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var serviceTag = Theme.Label("服务维护", 8.5f, Theme.Muted, FontStyle.Bold);
        serviceTag.Anchor = AnchorStyles.Left;
        serviceTag.Margin = new Padding(0, 0, 8, 6);
        var serviceRow = new FlowLayoutPanel { Anchor = AnchorStyles.Left, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 0, 0, 4) };
        _installRepair = CreateButton(AppIcon.None, "安装 SessionCore", 136, false, async (_, _) => await InstallOrRepairAsync());
        _startupItems = CreateButton(AppIcon.Settings, "Core 启动项", 124, false, (_, _) => OpenStartupItems());
        _rotateToken = CreateButton(AppIcon.Refresh, "重置连接密钥", 126, false, async (_, _) => await RotateTokenAsync());
        _uninstall = CreateButton(AppIcon.Delete, "卸载 SessionCore", 140, false, async (_, _) => await UninstallAsync());
        _uninstall.Destructive = true;
        serviceRow.Controls.AddRange([_installRepair, _startupItems, _rotateToken, _uninstall]);

        var mediationTag = Theme.Label("系统支持", 8.5f, Theme.Muted, FontStyle.Bold);
        mediationTag.Anchor = AnchorStyles.Left;
        mediationTag.Margin = new Padding(0, 0, 8, 2);
        var mediationRow = new FlowLayoutPanel { Anchor = AnchorStyles.Left, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty };
        _installMediation = CreateButton(AppIcon.None, "启用系统支持", 124, false, async (_, _) => await InstallMediationAsync());
        _restoreMediation = CreateButton(AppIcon.None, "还原系统支持", 124, false, async (_, _) => await RestoreMediationAsync());
        mediationRow.Controls.AddRange([_installMediation, _restoreMediation]);

        advLayout.Controls.Add(serviceTag, 0, 0);
        advLayout.Controls.Add(serviceRow, 1, 0);
        advLayout.Controls.Add(mediationTag, 0, 1);
        advLayout.Controls.Add(mediationRow, 1, 1);
        advCard.Controls.Add(advLayout);

        _managedButtons = [_enableChild, _quickEnable, _installRepair, _uninstall, _installMediation, _restoreMediation, _useCore, _useChild, _rotateToken, _refresh, _startupItems];

        // Dark Terminal Log Card (contains the single multiline read-only TextBox)
        var logCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.Canvas,
            BorderColor = Theme.CanvasBorder,
            CornerRadius = 10,
            Padding = new Padding(14, 10, 14, 12),
            Margin = Padding.Empty
        };
        var logShell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, BackColor = Theme.Canvas };
        logShell.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        logShell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var logHeader = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 4), BackColor = Theme.Canvas };
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var logTitle = Theme.Label("活动日志", 8.5f, Theme.CanvasMuted, FontStyle.Bold);
        logTitle.Anchor = AnchorStyles.Left;
        _copyLog = new ActionButton(AppIcon.Copy, "复制日志", (_, _) => CopyLog())
        {
            DarkSurface = true,
            Quiet = true,
            Height = 24,
            AutoSize = true,
            Margin = Padding.Empty
        };
        logHeader.Controls.Add(logTitle, 0, 0);
        logHeader.Controls.Add(_copyLog, 1, 0);

        _log = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            Font = Theme.MonoFont(8.75f),
            BackColor = Theme.Canvas,
            ForeColor = Theme.CanvasText,
            BorderStyle = BorderStyle.None
        };
        logShell.Controls.Add(logHeader, 0, 0);
        logShell.Controls.Add(_log, 0, 1);
        logCard.Controls.Add(logShell);

        // Footer
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 12, 0, 0),
            Margin = Padding.Empty
        };
        var close = new ActionButton(AppIcon.Close, "关闭", (_, _) => Close()) { AutoSize = true, Margin = Padding.Empty, AccessibleName = "关闭" };
        var logs = new ActionButton(AppIcon.Folder, "打开日志目录", (_, _) => OpenLogs()) { AutoSize = true, Margin = new Padding(0, 0, 8, 0), AccessibleName = "打开日志目录" };
        _tips.SetToolTip(close, "关闭管理面板");
        _tips.SetToolTip(logs, "在资源管理器中打开日志目录");
        footer.Controls.Add(close);
        footer.Controls.Add(logs);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(cards, 0, 1);
        root.Controls.Add(quickCard, 0, 2);
        root.Controls.Add(advCard, 0, 3);
        root.Controls.Add(logCard, 0, 4);
        root.Controls.Add(footer, 0, 5);
        Controls.Add(root);

        _copyLogTimer.Tick += (_, _) =>
        {
            _copyLogTimer.Stop();
            _copyLog.Success = false;
            _copyLog.Text = "复制日志";
        };

        CancelButton = close;
        ResumeLayout(true);

        AppendLog("管理面板已打开。状态检查不会修改系统；安装、卸载和系统支持操作需要管理员权限。");
        if (refresh) _ = RefreshAsync(force: true);
    }

    private static RoundedCardPanel CreateStatusCard(string title, out StatusPill pill, out Label value, out Label detail, Padding margin)
    {
        var panel = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            CornerRadius = 10,
            AccentColor = Theme.BorderStrong,
            AccentTop = true,
            Margin = margin,
            Padding = new Padding(14, 14, 14, 10)
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var topRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        topRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        topRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var heading = Theme.Label(title, 8.5f, Theme.Muted, FontStyle.Bold);
        heading.Anchor = AnchorStyles.Left;
        pill = new StatusPill { Anchor = AnchorStyles.Right };
        pill.ApplyTone("检测中", Theme.Muted, Theme.SurfaceHover, Theme.Border, Theme.Muted);
        topRow.Controls.Add(heading, 0, 0);
        topRow.Controls.Add(pill, 1, 0);

        value = Theme.Label("检查中…", 11.5f, Theme.Text, FontStyle.Bold);
        value.Anchor = AnchorStyles.Left;

        detail = Theme.Label("", 8.25f, Theme.TextSecondary);
        detail.AutoSize = false;
        detail.Dock = DockStyle.Fill;
        detail.AutoEllipsis = true;

        layout.Controls.Add(topRow, 0, 0);
        layout.Controls.Add(value, 0, 1);
        layout.Controls.Add(detail, 0, 2);
        panel.Controls.Add(layout);
        return panel;
    }

    private static ActionButton CreateButton(AppIcon icon, string text, int width, bool primary, EventHandler clicked)
    {
        var button = new ActionButton(icon, text, clicked, primary) { Margin = new Padding(0, 0, 8, 6) };
        if (text.Length == 0)
        {
            button.Width = Math.Max(width, Theme.Scale(button, 34));
            return button;
        }
        var textWidth = TextRenderer.MeasureText(text, Theme.UiFont(9f), Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        button.Width = Math.Max(width, textWidth + Theme.Scale(button, icon == AppIcon.None ? 30 : 54));
        return button;
    }

    private void CopyLog()
    {
        if (string.IsNullOrWhiteSpace(_log.Text)) return;
        Clipboard.SetText(_log.Text);
        _copyLog.Success = true;
        _copyLog.Text = "已复制";
        _copyLogTimer.Stop();
        _copyLogTimer.Start();
    }

    private async Task RefreshAsync(bool force = false)
    {
        if (_refreshing || (!force && _busy)) return;
        _refreshing = true;
        try
        {
            var backendTask = Task.Run(() => CoreBackendDiagnostics.InspectAsync(CancellationToken.None));
            var coreTask = Task.Run(() => SessionCoreStatusInspector.InspectAsync(CancellationToken.None));
            await Task.WhenAll(backendTask, coreTask);
            if (IsDisposed) return;
            var backend = backendTask.Result;
            var core = coreTask.Result;
            _coreStatus = core;
            UpdateBackendCard(backend);
            UpdateCoreCard(core);
            UpdateMediationCard(core.TermServiceMediation);
            UpdateActionStates(backend.Backend);
        }
        catch (Exception error)
        {
            _backendCard.AccentColor = Theme.Red;
            _backendPill.ApplyTone("失败", Theme.Red, Theme.RedSoft, Theme.RedBorder, Theme.Red);
            _backendValue.Text = "检查失败";
            _backendDetail.Text = error.Message;
            AppendLog("状态检查失败：" + error.Message);
        }
        finally { _refreshing = false; }
    }

    private void UpdateBackendCard(CoreBackendDiagnostic backend)
    {
        bool isCore = backend.Backend == "core";
        _backendValue.Text = isCore ? "Core · 独立桌面" : "Child · 子桌面";
        bool healthy = isCore ? backend.ControlAuthenticated == true : true;
        _backendCard.AccentColor = isCore ? (healthy ? Theme.Blue : Theme.Amber) : Theme.Green;
        if (isCore)
        {
            if (healthy) _backendPill.ApplyTone("已就绪", Theme.Blue, Theme.BlueSoft, Theme.BlueBorder, Theme.Blue);
            else _backendPill.ApplyTone("未连接", Theme.Amber, Theme.AmberSoft, Theme.AmberBorder, Theme.Amber);
        }
        else
        {
            _backendPill.ApplyTone("默认", Theme.Green, Theme.GreenSoft, Theme.GreenBorder, Theme.Green);
        }

        var control = isCore
            ? backend.ControlAuthenticated == true ? "本地连接正常" : backend.ControlError ?? "本地连接未就绪"
            : "标准模式";
        string child;
        try { child = Native.ChildSessionsEnabled() ? "子桌面已启用" : "子桌面未启用"; }
        catch { child = "子桌面状态未知"; }
        _backendDetail.Text = "来源 " + backend.BackendSource + " · " + control + " · " + child;
    }

    private void UpdateCoreCard(SessionCoreStatus core)
    {
        if (!core.Installed)
        {
            _coreCard.AccentColor = Theme.BorderStrong;
            _corePill.ApplyTone("未安装", Theme.Muted, Theme.SurfaceHover, Theme.Border, Theme.Muted);
            _coreValue.Text = "未安装";
            _coreDetail.Text = "点击「启用 Core 后端」或「安装 SessionCore」开始配置";
            return;
        }
        var running = core.ServiceState == SessionCoreServiceState.Running;
        var authed = core.ControlAuthenticated == true;
        _coreCard.AccentColor = running && authed ? Theme.Green : running ? Theme.Amber : Theme.Red;
        if (running && authed) _corePill.ApplyTone("运行中", Theme.Green, Theme.GreenSoft, Theme.GreenBorder, Theme.Green);
        else if (running) _corePill.ApplyTone("待就绪", Theme.Amber, Theme.AmberSoft, Theme.AmberBorder, Theme.Amber);
        else _corePill.ApplyTone("未运行", Theme.Red, Theme.RedSoft, Theme.RedBorder, Theme.Red);

        _coreValue.Text = running ? "服务运行中" : "服务 " + core.ServiceState;
        var control = authed ? "本地连接正常" : core.ControlReachable ? "本地服务未就绪" : core.ControlError ?? "本地连接未检查";
        _coreDetail.Text = "PID " + (core.ServicePid?.ToString() ?? "-") + " · " + control;
    }

    private void UpdateMediationCard(TermServiceMediationStatus? mediation)
    {
        if (mediation is null)
        {
            _mediationCard.AccentColor = Theme.BorderStrong;
            _mediationPill.ApplyTone("不可用", Theme.Muted, Theme.SurfaceHover, Theme.Border, Theme.Muted);
            _mediationValue.Text = "不可用";
            _mediationDetail.Text = "安装 SessionCore 后可评估并启用";
            return;
        }
        _mediationValue.Text = mediation.Installed ? "已启用" : "未启用";
        if (mediation.Installed)
        {
            _mediationCard.AccentColor = Theme.Green;
            _mediationPill.ApplyTone("已启用", Theme.Green, Theme.GreenSoft, Theme.GreenBorder, Theme.Green);
        }
        else if (mediation.TermsrvSupported)
        {
            _mediationCard.AccentColor = Theme.Blue;
            _mediationPill.ApplyTone("支持", Theme.Blue, Theme.BlueSoft, Theme.BlueBorder, Theme.Blue);
        }
        else
        {
            _mediationCard.AccentColor = Theme.Amber;
            _mediationPill.ApplyTone("受限", Theme.Amber, Theme.AmberSoft, Theme.AmberBorder, Theme.Amber);
        }

        var support = mediation.TermsrvSupported ? "当前系统已验证" : mediation.TermsrvPatchPatternMatched ? "当前系统未验证" : "当前系统不支持";
        var version = mediation.TermsrvFileVersion?.Split(' ')[0] ?? "未知版本";
        _mediationDetail.Text = version + " · " + support;
    }

    private void UpdateActionStates(string? currentBackend = null)
    {
        var installed = _coreStatus?.Installed == true;
        var mediation = _coreStatus?.TermServiceMediation;
        _installRepair.Text = installed ? "修复 SessionCore" : "安装 SessionCore";
        _uninstall.Enabled = !_busy && installed;
        _installMediation.Enabled = !_busy && installed && mediation is not null && !mediation.Installed && mediation.TermsrvSupported && mediation.PayloadPresent;
        _restoreMediation.Enabled = !_busy && mediation?.Installed == true;
        _useCore.Enabled = !_busy && installed;
        _rotateToken.Enabled = !_busy && installed && _coreStatus?.ControlAuthenticated == true;
        if (currentBackend is not null)
        {
            _useCore.Selected = currentBackend == "core";
            _useChild.Selected = currentBackend != "core";
        }
        foreach (var button in new[] { _enableChild, _quickEnable, _installRepair, _useChild, _refresh, _startupItems })
            button.Enabled = !_busy;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _busyPill.Visible = busy;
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
        var text = "启用 Core 后端会按需安装或修复 SessionCore、启用系统支持，并把默认后端切换为 Core。\n\n" +
                   "操作需要管理员权限。启用过程中会短暂重启远程桌面服务，可能断开活动远程连接。\n\n" +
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
                AppendLog("服务状态异常且系统支持已启用；先还原系统支持，修复后再重新启用。");
                RequireSuccess(await RunCoreStepAsync(["mediation", "restore"]), "mediation restore");
                status = await InspectCoreAsync();
            }
            if (!status.Installed)
                RequireSuccess(await RunCoreStepAsync(["install"]), "SessionCore install");
            else if (needsRepair)
                RequireSuccess(await RunCoreStepAsync(["repair"]), "SessionCore repair");
            else
                AppendLog("SessionCore 已安装且连接正常，跳过安装/修复。");

            status = await InspectCoreAsync();
            if (status.TermServiceMediation?.Installed != true)
            {
                var precheck = await Task.Run(TermServiceMediationManager.Evaluate);
                if (!precheck.CanInstall)
                    throw new InvalidOperationException("系统支持检查未通过：" + string.Join("；", precheck.BlockingReasons));
                RequireSuccess(await RunCoreStepAsync(["mediation", "install"]), "mediation install");
            }
            else AppendLog("系统支持已启用，跳过启用步骤。");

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
            AppendLog("系统支持正在使用当前安装文件；请先还原系统支持，再修复 SessionCore。");
            return;
        }
        var operation = status.Installed ? "repair" : "install";
        var prompt = status.Installed
            ? "修复会更新 SessionCore 安装文件，保留现有账户和配置。服务会短暂停止。是否继续？"
            : "安装会创建 SessionCore 服务、受管本地账户和本地配置。需要管理员权限。是否继续？";
        if (!Confirm(status.Installed ? "修复 SessionCore" : "安装 SessionCore", prompt)) return;
        await RunManagedOperationAsync(status.Installed ? "修复 SessionCore" : "安装 SessionCore", () => RunCoreStepAsync([operation]));
    }

    private async Task UninstallAsync()
    {
        if (_busy) return;
        var text = "卸载会停止并删除 SessionCore 服务、受管账户、安装文件和本地配置。若系统支持仍启用，会先还原系统远程桌面组件。此操作需要管理员权限。\n\n是否继续？";
        if (!Confirm("卸载 SessionCore", text, destructive: true)) return;
        await RunManagedOperationAsync("卸载 SessionCore", () => RunCoreStepAsync(["uninstall"]));
    }

    private async Task InstallMediationAsync()
    {
        if (_busy) return;
        var precheck = await Task.Run(TermServiceMediationManager.Evaluate);
        if (!precheck.CanInstall)
        {
            var reasons = string.Join("\n", precheck.BlockingReasons);
            AppendLog("系统支持检查未通过：" + reasons);
            MessageBox.Show(this, "当前系统不能启用 Core 系统支持：\n\n" + reasons, "系统支持检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var warnings = precheck.Warnings.Length == 0 ? "" : "\n\n注意：\n" + string.Join("\n", precheck.Warnings);
        if (!Confirm("启用系统支持", "启用后 Core 后端才能使用独立桌面。操作会短暂停止并重启远程桌面服务，可能断开活动远程连接。原系统配置会自动备份。" + warnings + "\n\n是否继续？")) return;
        await RunManagedOperationAsync("启用系统支持", () => RunCoreStepAsync(["mediation", "install"]));
    }

    private async Task RestoreMediationAsync()
    {
        if (_busy) return;
        if (!Confirm("还原系统支持", "还原会恢复系统远程桌面组件，并短暂重启远程桌面服务。Core 独立桌面将不可用。是否继续？", destructive: true)) return;
        await RunManagedOperationAsync("还原系统支持", () => RunCoreStepAsync(["mediation", "restore"]));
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
            AppendLog("提示：切换回 Child 不会自动还原系统支持；如不再需要 Core，请单独执行“还原系统支持”。");
        await RunManagedOperationAsync("切换到 Child 后端", () => RunBackendStepAsync(["use", "child"]));
    }

    private async Task RotateTokenAsync()
    {
        if (_busy) return;
        await RunManagedOperationAsync("重置连接密钥", () => RunCoreStepAsync(["rotate-token"]));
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

    private bool Confirm(string title, string text, bool destructive = false) =>
        ConfirmDialog.Show(this, title, text, destructive ? "确认执行" : "继续", "取消", destructive);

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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tips.Dispose();
            _copyLogTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
