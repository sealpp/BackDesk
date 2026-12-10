using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BackDesk.Interop;
using BackDesk.Runtime;

namespace BackDesk.UI;

internal sealed partial class DesktopHost : Form
{
    private readonly Panel _viewport = new() { Dock = DockStyle.Fill, BackColor = Theme.Canvas };
    private readonly TableLayoutPanel _empty = new() { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, BackColor = Theme.Canvas };
    private readonly Label _statusLabel = Theme.Label("桌面未启动", 9f, Theme.Muted);
    private readonly Label _modeLabel = Theme.Label("", 9f, Theme.Muted);
    private readonly Label _dot = Theme.Label("●", 10f, Theme.Muted);
    private readonly ActionButton _start;
    private readonly ActionButton _stop;
    private readonly ActionButton _take;
    private readonly ActionButton _signin;
    private readonly ActionButton _diagnostics;
    private readonly ActionButton _maximize;
    private readonly ActionButton _upscale;
    private readonly Label _emptyTitle;
    private readonly ActionButton _emptyAction;
    private readonly SignInPanel _loginPanel = new() { Visible = false };
    private readonly NotifyIcon _tray;
    private readonly ToolTip _tips = new() { InitialDelay = 350, AutoPopDelay = 5000 };
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 2000 };
    private readonly AgentSidebar _sidebar = new() { Visible = false };
    private readonly Panel _viewportStrip = new() { Dock = DockStyle.Top, Height = 36, BackColor = Theme.Surface, Visible = false };
    private ActionButton? _stripTake;
    private ActionButton? _stripScale;
    private readonly Panel _narrowStrip = new() { Width = 14, BackColor = Theme.Surface, Visible = false, Cursor = Cursors.Hand };
    private readonly System.Windows.Forms.Timer _flyoutTimer = new() { Interval = 350 };
    private bool _sidebarCollapsed;
    private bool _coreLayoutCache;
    private readonly TableLayoutPanel shell;
    private readonly Panel sidebarFrame;
    private readonly Panel canvasFrame;
    private readonly Label _contextLabel = Theme.Label("", 9f, Theme.Muted);
    private RdpControl? _rdp;
    private RdpControl? _coreRdp;
    private TaskCompletionSource? _coreLoggedIn;
    private bool _coreConnectFailed;
    private IDisposable? _coreInputLease;
    private bool _allowClose;
    private bool _watching;
    private DesktopSettings _settings = DesktopSettings.Load();
    private ViewerSettings _viewerSettings = ViewerSettings.Load();

    internal DesktopHost(bool show)
    {
        SuspendLayout();
        Theme.Style(this, "BackDesk", new Size(1180, 780));
        MinimumSize = new Size(820, 560);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = Padding.Empty };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        var toolbar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Theme.Surface, Padding = new Padding(12, 8, 12, 8), Margin = Padding.Empty };
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var commands = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
        var utilities = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
        var mcp = new ActionButton(AppIcon.Config, "", (_, _) => ShowConfiguration()) { AccessibleName = "MCP 配置" };
        var backend = new ActionButton(AppIcon.Monitor, "", (_, _) => ShowBackendManager()) { AccessibleName = "后端与系统管理", Margin = Padding.Empty };
        var settings = new ActionButton(AppIcon.Settings, "", (_, _) => ShowSettings()) { AccessibleName = "设置", Margin = Padding.Empty };
        _tips.SetToolTip(mcp, "MCP 配置"); _tips.SetToolTip(backend, "后端与系统管理"); _tips.SetToolTip(settings, "设置");
        _start = new ActionButton(AppIcon.Play, "启动", async (_, _) => await StartDesktopAsync(false), true) { AutoSize = true };
        _stop = new ActionButton(AppIcon.Stop, "结束", async (_, _) => await ConfirmStopAsync()) { Destructive = true, Quiet = true, AutoSize = true, Margin = new Padding(8, 0, 0, 0) };
        _take = new ActionButton(AppIcon.Pointer, "接管", (_, _) => ToggleInput()) { AutoSize = true };
        _signin = new ActionButton(AppIcon.LogIn, "登录", async (_, _) => await StartDesktopAsync(true)) { AutoSize = true };
        _maximize = new ActionButton(AppIcon.Maximize, "", (_, _) => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized) { AccessibleName = "最大化" };
        _upscale = new ActionButton(AppIcon.ZoomIn, "", (_, _) => ToggleUpscaling()) { AccessibleName = "放大画面" };
        commands.Controls.AddRange([_start, _take, _signin, _stop]);
        utilities.Controls.AddRange([_upscale, _maximize, mcp, backend, settings]);
        toolbar.Controls.Add(commands, 0, 0); toolbar.Controls.Add(utilities, 2, 0);
        _tips.SetToolTip(_start, "启动或重新连接桌面");
        _tips.SetToolTip(_stop, "结束桌面，关闭其中的应用");
        _tips.SetToolTip(_take, "切换只读观看与人工接管");
        _tips.SetToolTip(_signin, "使用账户密码登录子桌面");
        _tips.SetToolTip(_maximize, "最大化 / 还原（F11）");

        canvasFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 0, 12, 0) };
        canvasFrame.Controls.Add(_viewport);
        _contextLabel.Dock = DockStyle.Fill; _contextLabel.TextAlign = ContentAlignment.MiddleLeft; _contextLabel.Padding = new Padding(8, 0, 0, 0); _contextLabel.Margin = Padding.Empty;
        _viewportStrip.Controls.Add(_contextLabel);
        canvasFrame.Controls.Add(_viewportStrip);
        _viewportStrip.BringToFront();
        sidebarFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 0, 0, 0), Margin = Padding.Empty };
        sidebarFrame.Controls.Add(_sidebar);
        shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, Padding = Padding.Empty };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 236));
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var shellHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        shell.Controls.Add(canvasFrame, 1, 0);
        // The sidebar lives permanently in this overlay host: it is never re-parented,
        // which eliminates the mount-state corruption that blanked the panel. Column 0
        // width alone decides whether the viewport is pushed aside (pinned) or the
        // sidebar floats above it (flyout).
        sidebarFrame.Dock = DockStyle.None;
        sidebarFrame.Width = 236;
        shellHost.Controls.Add(sidebarFrame);
        sidebarFrame.BringToFront();
        void SyncSidebarOverlay() { sidebarFrame.Bounds = new Rectangle(0, 0, 236, shellHost.Height); }
        shellHost.Resize += (_, _) => SyncSidebarOverlay();
        SyncSidebarOverlay();
        _viewport.Resize += (_, _) => LayoutRdp();
        _empty.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _empty.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _empty.RowStyles.Add(new RowStyle(SizeType.Absolute, 65));
        _empty.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        _empty.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _empty.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var screen = new IconView(AppIcon.Monitor) { Size = new Size(36, 36), ForeColor = Color.FromArgb(119, 156, 230), Anchor = AnchorStyles.None, AccessibleName = "桌面", AccessibleRole = AccessibleRole.Graphic };
        _emptyTitle = Theme.Label("桌面尚未启动", 14f, Color.FromArgb(231, 237, 247)); _emptyTitle.Anchor = AnchorStyles.None;
        _emptyAction = new ActionButton(AppIcon.Play, "启动桌面", async (_, _) => await StartDesktopAsync(_state.Phase == "needs_sign_in"), true) { Width = 136, Anchor = AnchorStyles.None };
        var emptyActions = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Anchor = AnchorStyles.None, Margin = Padding.Empty };
        _emptyAction.Margin = new Padding(0, 12, 0, 12);
        emptyActions.Controls.Add(_emptyAction, 0, 0);
        emptyActions.Controls.Add(_loginPanel, 0, 1);
        _loginPanel.LoginRequested += async () => await SubmitLoginAsync();
        _loginPanel.CancelRequested += CancelSignIn;
        _empty.Controls.Add(screen, 0, 1); _empty.Controls.Add(_emptyTitle, 0, 2); _empty.Controls.Add(emptyActions, 0, 3);
        _viewport.Controls.Add(_empty);

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Padding = new Padding(12, 0, 12, 0), Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _dot.Anchor = AnchorStyles.Left; _dot.Margin = new Padding(0, 0, 8, 0);
        _statusLabel.AutoSize = false; _statusLabel.AutoEllipsis = true; _statusLabel.Dock = DockStyle.Fill; _statusLabel.TextAlign = ContentAlignment.MiddleLeft; _statusLabel.Margin = Padding.Empty;
        _modeLabel.Anchor = AnchorStyles.Right; _modeLabel.Margin = new Padding(8, 0, 0, 0);
        var footerActions = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
        _diagnostics = new ActionButton(AppIcon.Info, "", (_, _) => ShowDiagnostics()) { Size = new Size(24, 24), Anchor = AnchorStyles.Right, Margin = new Padding(8, 0, 0, 0), AccessibleName = "查看诊断" };
        _tips.SetToolTip(_diagnostics, "查看诊断");
        footerActions.Controls.Add(_modeLabel, 0, 0); footerActions.Controls.Add(_diagnostics, 1, 0);
        footer.Controls.Add(_dot, 0, 0); footer.Controls.Add(_statusLabel, 1, 0); footer.Controls.Add(footerActions, 2, 0);
        shellHost.Controls.Add(shell);
        root.Controls.Add(toolbar, 0, 0); root.Controls.Add(shellHost, 0, 1); root.Controls.Add(footer, 0, 2);
        var coreLayout = BackendSelection.Load().CoreSelected;
        _coreLayoutCache = coreLayout;
        shell.ColumnStyles[0].Width = coreLayout ? 236 : 0;
        sidebarFrame.Visible = coreLayout;
        _sidebar.Visible = coreLayout;
        if (coreLayout)
        {
            // Session-scoped actions live on the cards, viewport-scoped ones on dedicated
            // strip controls; the window toolbar keeps only window-global actions. The
            // strip buttons are separate instances positioned explicitly - sharing the
            // toolbar instances broke their layout in non-flow containers.
            _stripTake = new ActionButton(AppIcon.Pointer, "接管", (_, _) => ToggleInput()) { Size = new Size(84, 28), AutoSize = false };
            _stripScale = new ActionButton(AppIcon.ZoomIn, "", (_, _) => ToggleUpscaling()) { AccessibleName = "放大画面", Size = new Size(30, 28), AutoSize = false };
            _viewportStrip.Controls.Add(_stripScale);
            _viewportStrip.Controls.Add(_stripTake);
            // The fill-docked context label is opaque and would paint over the strip
            // buttons; keep it at the bottom of the z-order.
            _stripTake.BringToFront();
            _stripScale.BringToFront();
            PositionStripButtons();
            _viewportStrip.Resize += (_, _) => PositionStripButtons();
        }
        _sidebar.ActionRequested += (agentId, action) => ConfirmSidebarAction(agentId, action);
        _sidebar.ModeToggleRequested += () => _sidebar.Compact = !_sidebar.Compact;
        _sidebar.PinToggleRequested += () => SetSidebarCollapsed(!_sidebarCollapsed);
        _sidebar.Pinned = true;
        _narrowStrip.MouseEnter += (_, _) => ShowFlyout();
        _narrowStrip.Click += (_, _) => SetSidebarCollapsed(false);
        _narrowStrip.Paint += (_, pe) =>
        {
            using var brush = new SolidBrush(Theme.Muted);
            var cy = _narrowStrip.Height / 2;
            pe.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            pe.Graphics.FillPolygon(brush, new[] { new Point(4, cy - 5), new Point(4, cy + 5), new Point(10, cy) });
        };
        sidebarFrame.VisibleChanged += (_, _) =>
        {
            if (!sidebarFrame.Visible || !_sidebarCollapsed) return;
        };
        _flyoutTimer.Tick += (_, _) =>
        {
            var cursorInPanel = sidebarFrame.RectangleToScreen(sidebarFrame.ClientRectangle).Contains(Cursor.Position);
            var cursorInStrip = _narrowStrip.RectangleToScreen(_narrowStrip.ClientRectangle).Contains(Cursor.Position);
            if (!cursorInPanel && !cursorInStrip)
            {
                _flyoutTimer.Stop();
                HideFlyout();
            }
        };
        canvasFrame.Resize += (_, _) => _narrowStrip.Bounds = new Rectangle(0, 0, 14, canvasFrame.Height);
        canvasFrame.Controls.Add(_narrowStrip);
        _sidebar.SelectionChanged += id =>
        {
            if (id is null || string.Equals(id, _selectedAgentId, StringComparison.Ordinal)) return;
            _selectedAgentId = id;
            OnMonitorChanged();
        };
        Controls.Add(root);

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开 BackDesk", null, (_, _) => Reveal());
        menu.Items.Add("启动桌面", null, async (_, _) => await StartDesktopAsync(false));
        menu.Items.Add("登录…", null, async (_, _) => await StartDesktopAsync(true));
        menu.Items.Add("后端与系统管理…", null, (_, _) => ShowBackendManager());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("结束桌面…", null, async (_, _) => await ConfirmStopAsync());
        menu.Items.Add("结束桌面并退出…", null, async (_, _) => { if (await ConfirmStopAsync()) { _allowClose = true; Close(); } });
        _tray = new NotifyIcon { Icon = Icon, Text = "BackDesk", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => Reveal();
        _watch.Tick += async (_, _) => await WatchAsync();
        _watch.Start();
        FormClosing += (_, e) => { if (!_allowClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); UpdateVisibleState(); } };
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.F11) { _maximize.PerformClick(); e.Handled = true; } };
        ResumeLayout(true);
        _ = Handle;
        InitializeRuntime();
        VisibleChanged += (_, _) => UpdateVisibleState();
        Resize += (_, _) => { UpdateVisibleState(); UpdateMaximizeButton(); };
    }

    internal void Reveal()
    {
        if (InvokeRequired) { BeginInvoke(Reveal); return; }
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        UpdateVisibleState();
    }

    private void UpdateVisibleState()
    {
        bool shown = Visible && WindowState != FormWindowState.Minimized;
        if (_monitor is not null) _monitor.CapturesEnabled = shown;
        bool viewOnly = !shown || _state.ViewOnly;
        bool coreReady = _state.Backend == "core" && _state.Ready;
        _rdp?.SetInput(!viewOnly);
        _coreRdp?.SetInput(!viewOnly && coreReady);
        if (coreReady && viewOnly) ReleaseCoreInputLease();
        if (_state.Visible != shown || _state.ViewOnly != viewOnly)
            SetState(_state with { Visible = shown, ViewOnly = viewOnly });
    }

    private void SyncUi()
    {
        if (IsDisposed) return;
        bool starting = _state.Phase is "starting" or "connecting" or "signing_in" or "starting_worker";
        bool stopping = _state.Phase == "stopping";
        bool coreMode = CoreBackendSelected() || (_state.Backend == "core" && _state.Phase != "stopped");
        bool coreActive = _state.Backend == "core" && _state.Phase != "stopped" && (_state.AgentId is not null || starting || stopping);
        bool coreReady = coreMode && _state.Ready;
        _statusLabel.Text = _state.Message;
        _tips.SetToolTip(_statusLabel, _state.Message);
        _dot.ForeColor = _state.Ready ? Theme.Green : _state.ErrorCode is not null ? Theme.Red : Theme.Muted;
        _modeLabel.Text = coreReady ? "Core · " + (_state.ViewOnly ? "只读" : "接管中") : _state.Ready ? (_state.ViewOnly ? "只读" : "接管中") : "";
        _modeLabel.ForeColor = _state.ViewOnly ? Theme.Muted : Theme.Blue;
        UpdateUpscaleButton();
        _start.Enabled = !starting && !stopping && !_state.Ready && _state.Phase != "needs_setup";
        _start.Visible = !coreMode && !_state.Ready && _state.Phase != "needs_sign_in" && !_showSignIn;
        _start.Text = _state.Phase == "detached" ? "重连" : "启动";
        _stop.Enabled = !stopping && (starting || _state.ChildSessionId is not null || coreActive || _state.Phase != "stopped");
        _stop.Visible = !coreMode && (starting || _state.ChildSessionId is not null);
        _take.Enabled = _state.Ready && Volatile.Read(ref _operationHeld) == 0;
        _take.Visible = _state.Ready && !coreMode;
        _take.Primary = _state.Ready && _state.ViewOnly;
        _take.Selected = !_state.ViewOnly;
        _take.Text = _state.ViewOnly ? "接管" : "交还";
        _take.Invalidate();
        if (_stripTake is not null)
        {
            _stripTake.Enabled = _take.Enabled;
            _stripTake.Visible = _state.Ready;
            _stripTake.Primary = _take.Primary;
            _stripTake.Selected = _take.Selected;
            _stripTake.Text = _take.Text;
            _stripTake.Invalidate();
            PositionStripButtons();
        }
        _signin.Visible = !coreMode && !_showSignIn && (_state.Phase is "needs_sign_in" or "detached" || _state.Phase == "error" && _rdp?.LoginCompleted != true);
        _signin.Primary = _state.Phase == "needs_sign_in";
        _signin.Enabled = !starting && !stopping;
        _diagnostics.Visible = _state.ErrorCode is not null;
        _emptyTitle.Text = starting ? _state.StartupStage switch
        {
            "capture" => "正在准备画面…",
            "input_method" => "正在准备输入法…",
            _ => "正在连接桌面…"
        } : stopping ? "正在结束桌面…" : _state.Phase switch
        {
            "needs_sign_in" => "登录子桌面",
            "needs_setup" => "需要启用子桌面",
            "error" => "桌面未能就绪",
            "detached" => "桌面连接已断开",
            _ => coreMode ? "Core 桌面尚未启动" : "桌面尚未启动"
        };
        _emptyAction.Text = _state.Phase == "needs_sign_in" ? "登录" : _state.Phase == "detached" ? "重新连接" : "启动桌面";
        _emptyAction.Symbol = _state.Phase == "needs_sign_in" ? AppIcon.LogIn : AppIcon.Play;
        _emptyAction.Enabled = !starting && !stopping && _state.Phase != "needs_setup";
        bool showSignIn = _showSignIn && !_state.Ready && !stopping;
        _empty.GetControlFromPosition(0, 1)!.Visible = !showSignIn;
        _empty.RowStyles[1].Height = showSignIn ? 0 : 65f * DeviceDpi / 96f;
        _loginPanel.Visible = showSignIn;
        _emptyAction.Visible = !showSignIn && !coreReady;
        _loginPanel.UpdateState(starting, _state.ErrorCode is not null ? _state.Message : _credentialNotice);
        _empty.Visible = !_state.Ready;
        if (_empty.Visible) _empty.BringToFront(); else if (coreReady) _coreRdp?.BringToFront(); else _rdp?.BringToFront();
        bool stripVisible = coreMode && coreReady;
        if (_viewportStrip.Visible != stripVisible) _viewportStrip.Visible = stripVisible;
        if (stripVisible)
        {
            var shortId = _state.AgentId is string aid && aid.StartsWith("backdesk-", StringComparison.Ordinal) ? aid["backdesk-".Length..] : _state.AgentId ?? "";
            _contextLabel.Text = shortId + (_state.RemoteSessionId is int rsid ? " · 会话 " + rsid : "") + (_state.ViewOnly ? " · 只读" : " · 接管中");
            _contextLabel.ForeColor = _state.ViewOnly ? Theme.Muted : Theme.Blue;
        }
        _tray.Text = "BackDesk · " + (_state.Ready ? (_state.ViewOnly ? "运行中" : "接管中") : starting ? "连接中" : "待命");
    }

    private void UpdateMaximizeButton()
    {
        bool maximized = WindowState == FormWindowState.Maximized;
        _maximize.Symbol = maximized ? AppIcon.Restore : AppIcon.Maximize;
        _maximize.AccessibleName = maximized ? "还原" : "最大化";
    }

    internal static Rectangle FitDesktop(Size available, Size desktop, bool allowUpscaling = false)
    {
        if (available.Width <= 0 || available.Height <= 0 || desktop.Width <= 0 || desktop.Height <= 0) return Rectangle.Empty;
        double scale = Math.Min(available.Width / (double)desktop.Width, available.Height / (double)desktop.Height);
        if (!allowUpscaling) scale = Math.Min(1, scale);
        int width = Math.Min(available.Width, (int)Math.Round(desktop.Width * scale));
        int height = Math.Min(available.Height, (int)Math.Round(desktop.Height * scale));
        return new Rectangle((available.Width - width) / 2, (available.Height - height) / 2, width, height);
    }

    private void LayoutRdp()
    {
        var viewer = _coreRdp is not null && _state.Backend == "core" ? _coreRdp : _rdp;
        if (viewer is null) return;
        var remote = viewer.RemoteDesktopSize;
        if (remote.Width <= 0 || remote.Height <= 0) return;
        var allowUpscale = _viewerSettings.AllowUpscaling && viewer.SupportsUpscaling;
        var bounds = FitDesktop(_viewport.ClientSize, remote, allowUpscale);
        if (bounds.Width > 0 && bounds.Height > 0 && viewer.Bounds != bounds) viewer.Bounds = bounds;
    }

    private void UpdateUpscaleButton()
    {
        bool supported = _state.Backend == "core" ? _coreRdp?.SupportsUpscaling == true : _rdp?.SupportsUpscaling == true;
        _upscale.Enabled = _state.Ready && supported;
        _upscale.Selected = supported && _viewerSettings.AllowUpscaling;
        _upscale.AccessibleName = _upscale.Selected ? "放大画面：已开启" : "放大画面：已关闭";
        _tips.SetToolTip(_upscale, _state.Ready && !supported ? "当前系统不支持画面放大"
            : _upscale.Selected ? "关闭画面放大" : "等比放大画面，保持桌面分辨率");
        _upscale.Invalidate();
        if (_stripScale is not null)
        {
            _stripScale.Enabled = _upscale.Enabled;
            _stripScale.Selected = _upscale.Selected;
            _stripScale.Invalidate();
        }
    }

    private void ToggleUpscaling()
    {
        var supported = _state.Backend == "core" ? _coreRdp?.SupportsUpscaling == true : _rdp?.SupportsUpscaling == true;
        if (!_state.Ready || !supported) return;
        _viewerSettings = _viewerSettings with { AllowUpscaling = !_viewerSettings.AllowUpscaling };
        try { _viewerSettings.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Error("viewer settings write", error); }
        UpdateUpscaleButton();
        LayoutRdp();
    }

    private void SetSidebarCollapsed(bool collapsed)
    {
        if (!_coreLayoutCache) return;
        _sidebarCollapsed = collapsed;
        _sidebar.Pinned = !collapsed;
        if (collapsed)
        {
            shell.ColumnStyles[0].Width = 0;
            sidebarFrame.Visible = false;
            _narrowStrip.Bounds = new Rectangle(0, 0, 14, canvasFrame.Height);
            _narrowStrip.Visible = true;
            _narrowStrip.BringToFront();
        }
        else
        {
            _narrowStrip.Visible = false;
            _flyoutTimer.Stop();
            shell.ColumnStyles[0].Width = 236;
            sidebarFrame.Visible = true;
            sidebarFrame.BringToFront();
        }
    }

    private void ShowFlyout()
    {
        if (!_sidebarCollapsed) return;
        // Pure overlay: the column stays at width zero so the viewport - and the ActiveX
        // session inside it - is never disturbed; the sidebar simply becomes visible above it.
        sidebarFrame.Visible = true;
        sidebarFrame.BringToFront();
        _flyoutTimer.Start();
    }

    private void HideFlyout()
    {
        if (_sidebarCollapsed) sidebarFrame.Visible = false;
    }

    private void PositionStripButtons()
    {
        if (_stripTake is null || _stripScale is null) return;
        int x = Math.Max(0, _viewportStrip.Width - 8);
        x -= _stripTake.Width;
        _stripTake.Location = new Point(Math.Max(0, x), 4);
        x -= 6 + _stripScale.Width;
        _stripScale.Location = new Point(Math.Max(0, x), 4);
    }

    private void ConfirmSidebarAction(string agentId, string action)
    {
        if (action == "stop")
        {
            var short_id = agentId.StartsWith("backdesk-", StringComparison.Ordinal) ? agentId["backdesk-".Length..] : agentId;
            if (MessageBox.Show(this, $"结束桌面现场 {short_id}？其中的应用将关闭。", "BackDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        }
        HandleSidebarAction(agentId, action);
    }

    private void ToggleInput()
    {
        if (!_state.Ready || Volatile.Read(ref _operationHeld) != 0) return;
        bool viewOnly = !_state.ViewOnly;
        if (_state.Backend == "core" && !viewOnly)
        {
            var lease = CoreInputLease.TryAcquire(_selectedAgentId ?? CoreAgentId);
            if (lease is null)
            {
                MessageBox.Show(this, "AI 正在操作 Core 桌面。请等待当前操作完成后再接管。", "BackDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _coreInputLease = lease;
        }
        if (_state.Backend == "core")
        {
            if (viewOnly) ReleaseCoreInputLease();
            _coreRdp?.SetInput(!viewOnly);
        }
        else _rdp?.SetInput(!viewOnly);
        SetState(_state with { ViewOnly = viewOnly });
        if (!viewOnly) { if (_state.Backend == "core") _coreRdp?.Focus(); else _rdp?.Focus(); }
    }

    private void ReleaseCoreInputLease()
    {
        var lease = _coreInputLease;
        if (lease is null) return;
        _coreInputLease = null;
        lease.Dispose();
    }

    private async Task<bool> ConfirmStopAsync()
    {
        if (_state.ChildSessionId is not null || _state.Phase is not "stopped")
            if (MessageBox.Show(this, "结束桌面？其中的应用将关闭。", "BackDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
        var state = await StopDesktopAsync();
        return state.Phase == "stopped";
    }

    private void ShowConfiguration()
    {
        using var dialog = new Form(); dialog.SuspendLayout(); Theme.Style(dialog, "MCP 配置", new Size(610, 340)); dialog.MinimizeBox = false; dialog.MaximizeBox = false;
        var format = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(24, 22), Width = 180 };
        format.Items.AddRange(["Codex", "通用 JSON"]);
        var text = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 10f), Location = new Point(24, 66), Size = new Size(562, 190), BackColor = Theme.Surface, BorderStyle = BorderStyle.FixedSingle, Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        format.SelectedIndexChanged += (_, _) => text.Text = Program.Configuration(format.SelectedIndex == 0);
        format.SelectedIndex = 0;
        var copy = new ActionButton(AppIcon.Copy, "复制", (_, _) => { Clipboard.SetText(text.Text); }) { Primary = true, Location = new Point(494, 278), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        dialog.Controls.AddRange([format, text, copy]); dialog.ResumeLayout(true); dialog.ShowDialog(this);
    }

    private void ShowBackendManager()
    {
        using var dialog = new BackendManagerDialog();
        dialog.ShowDialog(this);
    }

    private void ShowSettings()
    {
        RefreshSavedCredentials();
        using var dialog = new Form(); dialog.SuspendLayout(); Theme.Style(dialog, "设置", new Size(400, 350)); dialog.FormBorderStyle = FormBorderStyle.FixedDialog; dialog.MinimizeBox = false; dialog.MaximizeBox = false;
        var label = Theme.Label("桌面分辨率"); label.Location = new Point(24, 25);
        var sizes = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(24, 52), Width = 352 };
        sizes.Items.AddRange(["1280 × 720", "1600 × 900", "1920 × 1080"]);
        sizes.SelectedIndex = _settings.Width == 1280 ? 0 : _settings.Width == 1920 ? 2 : 1;
        var clipboard = new CheckBox { Text = "共享剪贴板", Checked = _settings.ShareClipboard, AutoSize = true, Location = new Point(24, 106) };
        var audio = new CheckBox { Text = "播放桌面声音", Checked = _settings.Audio, AutoSize = true, Location = new Point(24, 140) };
        var remembered = Theme.Label(_hasSavedCredentials ? "登录信息：已记住" : "登录信息：未记住"); remembered.Location = new Point(24, 184);
        var forget = new ActionButton(AppIcon.Delete, "忘记密码", (_, _) => { }) { Location = new Point(248, 174), Width = 128, Enabled = _hasSavedCredentials };
        var credentialNote = Theme.Label("忘记后，下次连接可能需要重新登录。", 8.5f, Theme.Muted); credentialNote.Location = new Point(24, 220);
        forget.Click += (_, _) =>
        {
            try
            {
                CredentialStore.Forget(Paths.Channel);
                _hasSavedCredentials = false; _credentialNotice = null; _loginPanel.Remember = false;
                remembered.Text = "登录信息：未记住"; forget.Enabled = false;
            }
            catch (System.ComponentModel.Win32Exception error) { credentialNote.Text = "未能忘记密码，请稍后重试。"; Log.Error("credential forget", error); }
        };
        var note = Theme.Label("显示设置下次连接时生效", 8.5f, Theme.Muted); note.Location = new Point(24, 268);
        var save = new ActionButton(AppIcon.Save, "保存", (_, _) =>
        {
            var dimensions = sizes.SelectedIndex switch { 0 => (1280, 720), 2 => (1920, 1080), _ => (1600, 900) };
            _settings = _settings with { Width = dimensions.Item1, Height = dimensions.Item2, ShareClipboard = clipboard.Checked, Audio = audio.Checked };
            _settings.Save(); dialog.Close();
        }, true) { Location = new Point(284, 292) };
        var about = new LinkLabel { Text = "关于 BackDesk", AutoSize = true, Location = new Point(24, 302), LinkColor = Theme.Muted, ActiveLinkColor = Theme.Blue, VisitedLinkColor = Theme.Muted };
        about.LinkClicked += (_, _) => ShowAbout();
        dialog.Controls.AddRange([label, sizes, clipboard, audio, remembered, forget, credentialNote, note, about, save]); dialog.ResumeLayout(true); dialog.ShowDialog(this);
    }

    private void ShowAbout()
    {
        using var dialog = new Form(); dialog.SuspendLayout(); Theme.Style(dialog, "关于 BackDesk", new Size(400, 238)); dialog.FormBorderStyle = FormBorderStyle.FixedDialog; dialog.MaximizeBox = false; dialog.MinimizeBox = false;
        var logo = new PictureBox { Image = Icon!.ToBitmap(), Size = new Size(40, 40), SizeMode = PictureBoxSizeMode.Zoom, Location = new Point(24, 24) };
        var title = Theme.Label("BackDesk", 14f); title.Font = new Font(title.Font, FontStyle.Bold); title.Location = new Point(82, 22);
        var version = Theme.Label("版本 " + BuildInfo.Version, 8.5f, Theme.Muted); version.Location = new Point(84, 52);
        var description = Theme.Label("为 AI 提供独立的 Windows 桌面"); description.Location = new Point(24, 98);
        var author = Theme.Label("seal++ · AGPL-3.0-only", 8.5f, Theme.Muted); author.Location = new Point(24, 130);
        var close = new ActionButton(AppIcon.Close, "关闭", (_, _) => dialog.Close()) { Location = new Point(288, 180) };
        dialog.Controls.AddRange([logo, title, version, description, author, close]); dialog.ResumeLayout(true); dialog.ShowDialog(this);
    }

    private void ShowDiagnostics()
    {
        using var dialog = new Form(); dialog.SuspendLayout(); Theme.Style(dialog, "诊断", new Size(570, 310)); dialog.MinimizeBox = false; dialog.MaximizeBox = false;
        var text = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9.5f), BorderStyle = BorderStyle.None, BackColor = Theme.Surface, Text = JsonSerializer.Serialize(_state, new JsonSerializerOptions(Paths.Json) { WriteIndented = true }) };
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 56, Padding = new Padding(16, 10, 16, 10), FlowDirection = FlowDirection.RightToLeft };
        footer.Controls.Add(new ActionButton(AppIcon.Copy, "复制", (_, _) => Clipboard.SetText(text.Text)));
        footer.Controls.Add(new ActionButton(AppIcon.Folder, "日志", (_, _) => { Directory.CreateDirectory(Paths.StateDirectory); Process.Start(new ProcessStartInfo("explorer.exe", Paths.StateDirectory) { UseShellExecute = true }); }));
        dialog.Padding = new Padding(18); dialog.Controls.Add(text); dialog.Controls.Add(footer); dialog.ResumeLayout(true); dialog.ShowDialog(this);
    }

    internal void CreateHiddenHost()
    {
        _ = Handle;
        ShowInTaskbar = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _watch.Dispose(); _tips.Dispose(); _tray.Dispose(); DisposeRuntime(); }
        base.Dispose(disposing);
    }
}
