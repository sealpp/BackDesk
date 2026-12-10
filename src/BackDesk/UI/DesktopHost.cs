using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;
using System.Text.Json.Nodes;
using BackDesk.Interop;
using BackDesk.Runtime;

namespace BackDesk.UI;

internal sealed partial class DesktopHost : Form
{
    private readonly Panel _viewport = new() { Dock = DockStyle.Fill, BackColor = Theme.Canvas };
    private readonly TableLayoutPanel _empty = new() { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Theme.Canvas };
    private readonly Label _statusLabel = Theme.Label("桌面未启动", 8.75f, Theme.TextSecondary);
    private readonly Label _modeLabel = Theme.Label("", 8.5f, Theme.Muted, FontStyle.Bold);
    private readonly Label _dot = Theme.Label("●", 9.5f, Theme.Muted);
    private readonly Label _shortcutHint = Theme.Label("F11 全屏 · Ctrl+Shift+T 接管", 8f, Theme.Muted);
    private readonly ActionButton _start;
    private readonly ActionButton _stop;
    private readonly ActionButton _take;
    private readonly ActionButton _signin;
    private readonly ActionButton _diagnostics;
    private readonly ActionButton _maximize;
    private readonly ActionButton _upscale;
    private readonly StatusPill _backendBadge = new() { Clickable = true, Margin = new Padding(6, 0, 0, 0) };
    private readonly Panel _leftDivider;
    private readonly StatusPill _takeoverPill = new() { Visible = false };
    private readonly ToastBanner _toast = new();
    private readonly Label _emptyTitle;
    private readonly Label _emptySubtitle;
    private readonly Panel _emptyIconBadge;
    private readonly StepProgressView _stepProgress = new() { Anchor = AnchorStyles.None, Margin = new Padding(0, 10, 0, 6) };
    private readonly ActionButton _emptyAction;
    private readonly ActionButton _emptySecondaryAction;
    private readonly FlowLayoutPanel _emptyActionRow;
    private readonly SignInPanel _loginPanel = new() { Visible = false };
    private readonly NotifyIcon _tray;
    private readonly ToolTip _tips = new() { InitialDelay = 300, AutoPopDelay = 5000 };
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 2000 };
    private readonly AgentSidebar _sidebar = new() { Visible = false };
    private readonly Panel _viewportStrip = new() { Dock = DockStyle.Top, Height = 42, BackColor = Theme.Surface, Visible = false };
    private readonly StatusPill _stripModePill = new();
    private ActionButton? _stripTake;
    private ActionButton? _stripScale;
    private readonly Panel _narrowStrip = new() { Width = 18, BackColor = Theme.SurfaceSubtle, Visible = false, Cursor = Cursors.Hand };
    private bool _narrowStripHover;
    private readonly System.Windows.Forms.Timer _flyoutTimer = new() { Interval = 350 };
    private bool _sidebarCollapsed;
    private bool _coreLayoutCache;
    private readonly TableLayoutPanel shell;
    private readonly TableLayoutPanel _root;
    private readonly Panel sidebarFrame;
    private readonly Panel canvasFrame;
    private readonly Label _contextLabel = Theme.Label("", 9.25f, Theme.Text, FontStyle.Bold);
    private RdpControl? _rdp;
    private RdpControl? _coreRdp;
    private TaskCompletionSource? _coreLoggedIn;
#pragma warning disable CS0414
    private bool _coreConnectFailed;
#pragma warning restore CS0414
    private IDisposable? _coreInputLease;
    private bool _allowClose;
    private bool _watching;
    private DesktopSettings _settings = DesktopSettings.Load();
    private ViewerSettings _viewerSettings = ViewerSettings.Load();

    internal DesktopHost(bool show)
    {
        SuspendLayout();
        Theme.Style(this, "BackDesk", new Size(1220, 800), Theme.Surface);
        MinimumSize = new Size(860, 580);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = Padding.Empty, BackColor = Theme.Background };
        _root = root;
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));

        // Top Toolbar
        var toolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Theme.Surface,
            Padding = new Padding(14, 8, 14, 8),
            Margin = Padding.Empty
        };
        toolbar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        toolbar.Paint += (_, pe) =>
        {
            using var pen = new Pen(Theme.Border, 1f);
            pe.Graphics.DrawLine(pen, 0, toolbar.Height - 1, toolbar.Width, toolbar.Height - 1);
        };

        var leftGroup = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Left,
            Margin = Padding.Empty
        };

        var brandIcon = new PictureBox
        {
            Image = Icon!.ToBitmap(),
            Size = new Size(20, 20),
            SizeMode = PictureBoxSizeMode.Zoom,
            Margin = new Padding(0, 6, 7, 0)
        };
        var brandTitle = Theme.Label("BackDesk", 10f, Theme.Text, FontStyle.Bold);
        brandTitle.Margin = new Padding(0, 6, 0, 0);
        _backendBadge.Margin = new Padding(8, 4, 2, 0);
        _backendBadge.Click += (_, _) => ShowBackendManager();
        _tips.SetToolTip(_backendBadge, "当前桌面后端 · 点击打开后端与系统管理");

        _leftDivider = CreateVerticalDivider();

        var commands = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Left,
            Margin = Padding.Empty
        };
        _start = new ActionButton(AppIcon.Play, "启动", async (_, _) => await StartDesktopAsync(false), true) { AutoSize = true };
        _stop = new ActionButton(AppIcon.Stop, "结束", async (_, _) => await ConfirmStopAsync()) { Destructive = true, Quiet = true, AutoSize = true, Margin = new Padding(4, 0, 0, 0) };
        _take = new ActionButton(AppIcon.Pointer, "接管", (_, _) => ToggleInput()) { AutoSize = true };
        _signin = new ActionButton(AppIcon.LogIn, "登录", async (_, _) => await StartDesktopAsync(true)) { AutoSize = true };
        commands.Controls.AddRange([_start, _take, _signin, _stop]);

        leftGroup.Controls.AddRange([brandIcon, brandTitle, _backendBadge, _leftDivider, commands]);

        // Center area: hosts active takeover pill (Child mode) & transient ToastBanner (never clipped by ActiveX HWND)
        var centerHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Margin = Padding.Empty };
        _takeoverPill.ApplyTone("人工接管中 · AI 操作已暂停", Theme.Blue, Theme.BlueSoft, Theme.BlueBorder, Theme.Blue);
        centerHost.Controls.Add(_takeoverPill);
        centerHost.Controls.Add(_toast);
        void LayoutCenterHost()
        {
            _takeoverPill.Location = new Point(Math.Max(0, (centerHost.Width - _takeoverPill.Width) / 2), (centerHost.Height - _takeoverPill.Height) / 2);
            _toast.Location = new Point(Math.Max(0, (centerHost.Width - _toast.Width) / 2), (centerHost.Height - _toast.Height) / 2);
        }
        centerHost.Resize += (_, _) => LayoutCenterHost();
        _toast.SizeChanged += (_, _) => LayoutCenterHost();
        _toast.VisibleChanged += (_, _) =>
        {
            LayoutCenterHost();
            bool coreModeNow = CoreBackendSelected() || (_state.Backend == "core" && _state.Phase != "stopped");
            _takeoverPill.Visible = !coreModeNow && _state.Ready && !_state.ViewOnly && !_toast.Visible;
        };
        _takeoverPill.SizeChanged += (_, _) => LayoutCenterHost();

        var utilities = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty
        };
        _upscale = new ActionButton(AppIcon.ZoomIn, "", (_, _) => ToggleUpscaling()) { AccessibleName = "放大画面", Margin = new Padding(0, 0, 4, 0) };
        _maximize = new ActionButton(AppIcon.Maximize, "", (_, _) => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized) { AccessibleName = "最大化", Margin = Padding.Empty };
        var rightDivider = CreateVerticalDivider();
        var mcp = new ActionButton(AppIcon.Config, "MCP", (_, _) => ShowConfiguration()) { Quiet = true, AutoSize = true, AccessibleName = "MCP 配置", Margin = new Padding(0, 0, 4, 0) };
        var backend = new ActionButton(AppIcon.Monitor, "", (_, _) => ShowBackendManager()) { AccessibleName = "后端与系统管理", Margin = new Padding(0, 0, 4, 0) };
        var settings = new ActionButton(AppIcon.Settings, "", (_, _) => ShowSettings()) { AccessibleName = "设置", Margin = Padding.Empty };

        _tips.SetToolTip(_start, "启动或重新连接桌面");
        _tips.SetToolTip(_stop, "结束桌面，关闭其中的应用");
        _tips.SetToolTip(_take, "切换只读观看与人工接管（Ctrl+Shift+T）");
        _tips.SetToolTip(_signin, "使用账户密码登录子桌面");
        _tips.SetToolTip(_maximize, "最大化 / 还原（F11）");
        _tips.SetToolTip(mcp, "MCP 接入配置");
        _tips.SetToolTip(backend, "后端与系统管理");
        _tips.SetToolTip(settings, "偏好设置（Ctrl+,）");

        utilities.Controls.AddRange([_upscale, _maximize, rightDivider, mcp, backend, settings]);
        toolbar.Controls.Add(leftGroup, 0, 0);
        toolbar.Controls.Add(centerHost, 1, 0);
        toolbar.Controls.Add(utilities, 2, 0);

        // Main canvas area with takeover halo border
        canvasFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 8, 10, 8), BackColor = Theme.Background };
        canvasFrame.Paint += PaintCanvasHalo;
        canvasFrame.Controls.Add(_viewport);

        // Core mode viewport strip (SendToBack so Dock.Top reserves height before Dock.Fill _viewport)
        _viewportStrip.Padding = new Padding(12, 0, 10, 0);
        _viewportStrip.Paint += (_, pe) =>
        {
            using var pen = new Pen(Theme.Border, 1f);
            pe.Graphics.DrawLine(pen, 0, _viewportStrip.Height - 1, _viewportStrip.Width, _viewportStrip.Height - 1);
        };
        _contextLabel.AutoSize = true;
        _contextLabel.Anchor = AnchorStyles.Left;
        _contextLabel.Margin = Padding.Empty;
        _viewportStrip.Controls.Add(_contextLabel);
        _viewportStrip.Controls.Add(_stripModePill);
        canvasFrame.Controls.Add(_viewportStrip);
        _viewportStrip.SendToBack();
        _viewport.BringToFront();

        // Core sidebar overlay architecture (never re-parented)
        sidebarFrame = new Panel { Dock = DockStyle.Fill, Padding = Padding.Empty, Margin = Padding.Empty, BackColor = Theme.Background };
        sidebarFrame.Controls.Add(_sidebar);
        shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, Padding = Padding.Empty, BackColor = Theme.Background };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var shellHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Theme.Background };
        shell.Controls.Add(canvasFrame, 1, 0);

        sidebarFrame.Dock = DockStyle.None;
        sidebarFrame.Width = 250;
        shellHost.Controls.Add(sidebarFrame);
        sidebarFrame.BringToFront();
        void SyncSidebarOverlay()
        {
            var w = Theme.Scale(this, 250);
            sidebarFrame.Bounds = new Rectangle(0, 0, w, shellHost.Height);
            if (_coreLayoutCache && !_sidebarCollapsed) shell.ColumnStyles[0].Width = w;
        }
        shellHost.Resize += (_, _) => SyncSidebarOverlay();
        SyncSidebarOverlay();

        _viewport.Resize += (_, _) => LayoutRdp();

        // Dark stage empty / loading / sign-in / error state
        _empty.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _empty.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _empty.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
        _empty.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _empty.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _empty.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _empty.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        _emptyIconBadge = new FixedSizePanel(56) { Anchor = AnchorStyles.None, BackColor = Theme.Canvas, AccessibleName = "桌面", AccessibleRole = AccessibleRole.Graphic };
        _emptyIconBadge.Paint += PaintEmptyIconBadge;

        _emptyTitle = Theme.Label("桌面尚未启动", 15f, Theme.CanvasText, FontStyle.Bold);
        _emptyTitle.Anchor = AnchorStyles.None;
        _emptyTitle.Margin = new Padding(0, 6, 0, 4);

        _emptySubtitle = Theme.Label("启动独立 Windows 桌面供 AI 操作，主桌面保持不受干扰。", 9.25f, Theme.CanvasMuted);
        _emptySubtitle.Anchor = AnchorStyles.None;
        _emptySubtitle.MaximumSize = new Size(460, 0);
        _emptySubtitle.TextAlign = ContentAlignment.MiddleCenter;
        _emptySubtitle.Margin = new Padding(0, 2, 0, 8);

        _emptyAction = new ActionButton(AppIcon.Play, "启动桌面", async (_, _) => await StartDesktopAsync(_state.Phase == "needs_sign_in"), true)
        {
            Width = 148,
            Height = 36,
            Margin = new Padding(0, 0, 8, 0)
        };
        _emptySecondaryAction = new ActionButton(AppIcon.Config, "MCP 接入配置", (_, _) => HandleEmptySecondaryAction())
        {
            DarkSurface = true,
            AutoSize = false,
            Width = 148,
            Height = 36,
            Margin = Padding.Empty
        };

        _emptyActionRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.None,
            BackColor = Theme.Canvas,
            Margin = new Padding(0, 10, 0, 8)
        };
        _emptyActionRow.Controls.AddRange([_emptyAction, _emptySecondaryAction]);

        var emptyCenter = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            Anchor = AnchorStyles.None,
            BackColor = Theme.Canvas,
            Margin = Padding.Empty
        };
        emptyCenter.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        emptyCenter.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        emptyCenter.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        emptyCenter.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        emptyCenter.Controls.Add(_stepProgress, 0, 0);
        emptyCenter.Controls.Add(_emptyActionRow, 0, 1);
        emptyCenter.Controls.Add(_loginPanel, 0, 2);

        _loginPanel.LoginRequested += async () => await SubmitLoginAsync();
        _loginPanel.CancelRequested += CancelSignIn;

        _empty.Controls.Add(_emptyIconBadge, 0, 1);
        _empty.Controls.Add(_emptyTitle, 0, 2);
        _empty.Controls.Add(_emptySubtitle, 0, 3);
        _empty.Controls.Add(emptyCenter, 0, 4);
        _viewport.Controls.Add(_empty);

        // Footer status bar
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            Padding = new Padding(14, 4, 12, 4),
            Margin = Padding.Empty,
            BackColor = Theme.Surface
        };
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.Paint += (_, pe) =>
        {
            using var pen = new Pen(Theme.Border, 1f);
            pe.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _dot.Anchor = AnchorStyles.Left;
        _dot.Margin = new Padding(0, 0, 7, 0);
        _statusLabel.AutoSize = false;
        _statusLabel.AutoEllipsis = true;
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.Margin = Padding.Empty;

        _shortcutHint.Anchor = AnchorStyles.Right;
        _shortcutHint.Margin = new Padding(8, 0, 12, 0);
        _modeLabel.Anchor = AnchorStyles.Right;
        _modeLabel.Margin = new Padding(0, 0, 8, 0);

        var footerActions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty,
            BackColor = Theme.Surface
        };
        _diagnostics = new ActionButton(AppIcon.Info, "", (_, _) => ShowDiagnostics())
        {
            Size = new Size(26, 24),
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 4, 0, 0),
            AccessibleName = "查看诊断"
        };
        _tips.SetToolTip(_diagnostics, "查看运行诊断与日志");
        footerActions.Controls.AddRange([_shortcutHint, _modeLabel, _diagnostics]);
        footer.Controls.Add(_dot, 0, 0);
        footer.Controls.Add(_statusLabel, 1, 0);
        footer.Controls.Add(footerActions, 2, 0);

        shellHost.Controls.Add(shell);
        root.Controls.Add(toolbar, 0, 0);
        root.Controls.Add(shellHost, 0, 1);
        root.Controls.Add(footer, 0, 2);

        var coreLayout = BackendSelection.Load().CoreSelected;
        _coreLayoutCache = coreLayout;
        RefreshBackendBadge(coreLayout);
        shell.ColumnStyles[0].Width = coreLayout ? 250 : 0;
        sidebarFrame.Visible = coreLayout;
        _sidebar.Visible = coreLayout;

        if (coreLayout)
        {
            _stripTake = new ActionButton(AppIcon.Pointer, "接管", (_, _) => ToggleInput()) { Size = new Size(92, 30), AutoSize = false };
            _stripScale = new ActionButton(AppIcon.ZoomIn, "", (_, _) => ToggleUpscaling()) { AccessibleName = "放大画面", Size = new Size(32, 30), AutoSize = false };
            _tips.SetToolTip(_stripTake, "切换只读观看与人工接管（Ctrl+Shift+T）");
            _viewportStrip.Controls.Add(_stripScale);
            _viewportStrip.Controls.Add(_stripTake);
            _stripTake.BringToFront();
            _stripScale.BringToFront();
            PositionStripButtons();
            _viewportStrip.Resize += (_, _) => PositionStripButtons();
        }

        _sidebar.ActionRequested += (agentId, action) => ConfirmSidebarAction(agentId, action);
        _sidebar.ModeToggleRequested += () => _sidebar.Compact = !_sidebar.Compact;
        _sidebar.PinToggleRequested += () => SetSidebarCollapsed(!_sidebarCollapsed);
        _sidebar.NoticeRequested += notice => ShowToast(notice, ToastKind.Success);
        _sidebar.Pinned = true;

        _narrowStrip.MouseEnter += (_, _) => { _narrowStripHover = true; _narrowStrip.Invalidate(); ShowFlyout(); };
        _narrowStrip.MouseLeave += (_, _) => { _narrowStripHover = false; _narrowStrip.Invalidate(); };
        _narrowStrip.Click += (_, _) => SetSidebarCollapsed(false);
        _tips.SetToolTip(_narrowStrip, "展开工作空间侧边栏（Ctrl+B）");
        _narrowStrip.Paint += (_, pe) =>
        {
            var g = pe.Graphics;
            g.Clear(_narrowStripHover ? Theme.BlueSoft : Theme.SurfaceSubtle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var borderPen = new Pen(_narrowStripHover ? Theme.BlueBorder : Theme.Border, 1f);
            g.DrawLine(borderPen, _narrowStrip.Width - 1, 0, _narrowStrip.Width - 1, _narrowStrip.Height);
            var cy = _narrowStrip.Height / 2;
            using var pen = new Pen(_narrowStripHover ? Theme.Blue : Theme.Muted, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLines(pen, [new Point(6, cy - 5), new Point(11, cy), new Point(6, cy + 5)]);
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
        canvasFrame.Resize += (_, _) => _narrowStrip.Bounds = new Rectangle(0, 0, 18, canvasFrame.Height);
        canvasFrame.Controls.Add(_narrowStrip);

        _sidebar.SelectionChanged += id =>
        {
            if (id is null || string.Equals(id, _selectedAgentId, StringComparison.Ordinal)) return;
            _selectedAgentId = id;
            OnMonitorChanged();
        };
        Controls.Add(root);

        // Modern Tray Menu
        var menu = new ContextMenuStrip { Renderer = new ModernMenuRenderer(), Font = Theme.UiFont(9f) };
        menu.Items.Add("打开 BackDesk", null, (_, _) => Reveal());
        menu.Items.Add("启动桌面", null, async (_, _) => await StartDesktopAsync(false));
        menu.Items.Add("登录子桌面…", null, async (_, _) => await StartDesktopAsync(true));
        menu.Items.Add("后端与系统管理…", null, (_, _) => ShowBackendManager());
        menu.Items.Add(new ToolStripSeparator());
        var stopItem = menu.Items.Add("结束桌面…", null, async (_, _) => await ConfirmStopAsync());
        stopItem.ForeColor = Theme.Red;
        var quitItem = menu.Items.Add("结束桌面并退出…", null, async (_, _) => { if (await ConfirmStopAsync()) { _allowClose = true; Close(); } });
        quitItem.ForeColor = Theme.Red;
        _tray = new NotifyIcon { Icon = Icon, Text = "BackDesk", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => Reveal();

        _watch.Tick += async (_, _) => await WatchAsync();
        _watch.Start();
        FormClosing += (_, e) => { if (!_allowClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); UpdateVisibleState(); } };
        KeyPreview = true;
        KeyDown += HandleGlobalShortcuts;
        ResumeLayout(true);
        _ = Handle;
        InitializeRuntime();
        ApplyChromeHeights();
        VisibleChanged += (_, _) => UpdateVisibleState();
        Resize += (_, _) =>
        {
            UpdateVisibleState();
            UpdateMaximizeButton();
            _shortcutHint.Visible = ClientSize.Width >= 960;
        };
    }

    private static Panel CreateVerticalDivider()
    {
        var panel = new Panel { Size = new Size(1, 20), BackColor = Theme.Border, Margin = new Padding(10, 6, 10, 0) };
        return panel;
    }

    /// <summary>Panel that keeps an exact DPI-scaled square size no matter how layout or scaling passes measure it.</summary>
    private sealed class FixedSizePanel : Panel
    {
        private readonly int _edge;

        internal FixedSizePanel(int edge)
        {
            _edge = edge;
            Size = new Size(edge, edge);
        }

        protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
        {
            var edge = Theme.Scale(this, _edge);
            base.SetBoundsCore(x, y, edge, edge, specified);
        }
    }

    private void RefreshBackendBadge(bool coreMode)
    {
        if (coreMode)
            _backendBadge.ApplyTone("Core", Theme.Blue, Theme.BlueSoft, Theme.BlueBorder, Theme.Blue);
        else
            _backendBadge.ApplyTone("Child", Theme.Green, Theme.GreenSoft, Theme.GreenBorder, Theme.Green);
    }

    private void ShowToast(string message, ToastKind kind = ToastKind.Info)
    {
        if (IsDisposed) return;
        _toast.ShowMessage(message, kind);
    }

    private void HandleGlobalShortcuts(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F11)
        {
            _maximize.PerformClick();
            e.Handled = true;
            return;
        }
        // Avoid hijacking typing inside sign-in password box
        if (_loginPanel.Visible && _loginPanel.ContainsFocus) return;

        if (e.Control && e.Shift && e.KeyCode == Keys.T)
        {
            if (_state.Ready && Volatile.Read(ref _operationHeld) == 0) ToggleInput();
            e.Handled = true;
        }
        else if (e.Control && e.KeyCode is Keys.D0 or Keys.NumPad0)
        {
            if (_upscale.Enabled) ToggleUpscaling();
            e.Handled = true;
        }
        else if (e.Control && e.KeyCode == Keys.B && _coreLayoutCache)
        {
            SetSidebarCollapsed(!_sidebarCollapsed);
            e.Handled = true;
        }
        else if (e.Control && e.KeyCode == Keys.Oemcomma)
        {
            ShowSettings();
            e.Handled = true;
        }
    }

    private void PaintCanvasHalo(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var activeTakeover = _state.Ready && !_state.ViewOnly;
        var pad = canvasFrame.Padding;
        var rect = new RectangleF(pad.Left - 2, pad.Top - 2, Math.Max(1, canvasFrame.Width - pad.Horizontal + 3), Math.Max(1, canvasFrame.Height - pad.Vertical + 3));
        using var path = Theme.RoundedRect(rect, 6f);
        if (activeTakeover)
        {
            using var glow = new Pen(Color.FromArgb(70, Theme.Blue), 5f);
            g.DrawPath(glow, path);
            using var ring = new Pen(Theme.Blue, 2.2f);
            g.DrawPath(ring, path);
        }
        else
        {
            using var border = new Pen(Theme.BorderStrong, 1f);
            g.DrawPath(border, path);
        }
    }

    private void PaintEmptyIconBadge(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var (fill, border, iconColor, icon) = _state.Phase switch
        {
            "error" => (Color.FromArgb(69, 26, 36), Color.FromArgb(185, 28, 28), Color.FromArgb(252, 165, 165), AppIcon.Info),
            "needs_setup" => (Color.FromArgb(68, 46, 18), Color.FromArgb(217, 119, 6), Color.FromArgb(252, 211, 77), AppIcon.Settings),
            "needs_sign_in" => (Color.FromArgb(28, 46, 86), Color.FromArgb(59, 130, 246), Color.FromArgb(147, 197, 253), AppIcon.LogIn),
            _ => (Theme.CanvasElevated, Theme.CanvasBorder, Color.FromArgb(129, 174, 248), AppIcon.Monitor)
        };
        var edge = Math.Min(_emptyIconBadge.Width, _emptyIconBadge.Height) - 2;
        var ox = (_emptyIconBadge.Width - edge) / 2f;
        var oy = (_emptyIconBadge.Height - edge) / 2f;
        var rect = new RectangleF(ox + 1, oy + 1, edge - 2, edge - 2);
        using var path = Theme.RoundedRect(rect, edge / 4f);
        using (var bg = new SolidBrush(fill)) g.FillPath(bg, path);
        using (var pen = new Pen(border, 1.2f)) g.DrawPath(pen, path);
        var size = Theme.Scale(_emptyIconBadge, 26);
        AppIcons.Draw(g, icon, new Rectangle((int)(ox + (edge - size) / 2f), (int)(oy + (edge - size) / 2f), size, size), iconColor);
    }

    private void HandleEmptySecondaryAction()
    {
        if (_state.Phase == "needs_setup") ShowBackendManager();
        else if (_state.Phase == "error" || _state.ErrorCode is not null) ShowDiagnostics();
        else ShowConfiguration();
    }

    private void ApplyChromeHeights()
    {
        // Absolute TLP row heights are in unscaled design units and do not reliably follow DPI,
        // so pin the toolbar/footer rows to exact physical pixels once the handle (and real DPI) exists.
        _root.RowStyles[0].Height = Theme.Scale(this, 54);
        _root.RowStyles[2].Height = Theme.Scale(this, 34);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyChromeHeights();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyChromeHeights();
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
        bool activeTakeover = _state.Ready && !_state.ViewOnly;

        RefreshBackendBadge(coreMode);
        _leftDivider.Visible = !coreMode;
        _statusLabel.Text = _state.Message;
        _tips.SetToolTip(_statusLabel, _state.Message);
        _dot.ForeColor = _state.Ready ? (activeTakeover ? Theme.Blue : Theme.Green)
            : starting ? Theme.Blue
            : _state.ErrorCode is not null ? Theme.Red
            : Theme.Muted;
        _modeLabel.Text = coreReady ? "Core · " + (_state.ViewOnly ? "只读" : "接管中") : _state.Ready ? (_state.ViewOnly ? "只读" : "接管中") : "";
        _modeLabel.ForeColor = _state.ViewOnly ? Theme.Muted : Theme.Blue;

        _takeoverPill.Visible = !coreMode && activeTakeover && !_toast.Visible;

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
        _take.Text = _state.ViewOnly ? "接管" : "交还给 AI";
        _take.Invalidate();

        if (_stripTake is not null)
        {
            _stripTake.Enabled = _take.Enabled;
            _stripTake.Visible = _state.Ready;
            _stripTake.Primary = _take.Primary;
            _stripTake.Selected = _take.Selected;
            _stripTake.Text = _state.ViewOnly ? "接管" : "交还给 AI";
            _stripTake.Width = Theme.Scale(this, _state.ViewOnly ? 86 : 104);
            _stripTake.Invalidate();
            PositionStripButtons();
        }

        _signin.Visible = !coreMode && !_showSignIn && (_state.Phase is "needs_sign_in" or "detached" || _state.Phase == "error" && _rdp?.LoginCompleted != true);
        _signin.Primary = _state.Phase == "needs_sign_in";
        _signin.Enabled = !starting && !stopping;

        // Diagnostics icon is always accessible; highlights in red when an error occurred
        _diagnostics.Visible = true;
        _diagnostics.Destructive = _state.ErrorCode is not null;
        _diagnostics.Quiet = _state.ErrorCode is null;
        _diagnostics.Invalidate();

        _emptyTitle.Text = starting ? _state.StartupStage switch
        {
            "capture" => "正在准备画面…",
            "input_method" => "正在准备输入法…",
            "worker" => "正在启动桌面组件…",
            _ => "正在连接桌面…"
        } : stopping ? "正在结束桌面…" : _state.Phase switch
        {
            "needs_sign_in" => "登录子桌面",
            "needs_setup" => "需要启用 Windows 子桌面",
            "error" => "桌面未能就绪",
            "detached" => "桌面连接已断开",
            _ => coreMode ? "Core 桌面尚未启动" : "桌面尚未启动"
        };

        _emptySubtitle.Text = starting ? "首次启动通常只需数秒，主桌面可继续正常工作。"
            : stopping ? "正在安全注销独立桌面并清理会话进程…"
            : _state.Phase switch
            {
                "needs_sign_in" => "Windows 无法自动登录子桌面，请输入当前账户密码完成认证。",
                "needs_setup" => "请打开「后端与系统管理」启用子桌面，并在完成后完整注销重新登录 Windows。",
                "error" => string.IsNullOrWhiteSpace(_state.Message) ? "桌面启动过程遇到异常，可重试或查看详细诊断信息。" : _state.Message,
                "detached" => "显示连接已断开，但子桌面内的应用仍在后台保留，点击即可重新连接。",
                _ => coreMode ? "启动独立 Core 桌面，或让 AI 客户端通过 MCP 自动拉起桌面现场。" : "启动独立 Windows 子桌面供 AI 操作，你的主桌面与鼠标键盘保持不受干扰。"
            };

        int stepIndex = !starting ? -1 : _state.StartupStage switch
        {
            "input_method" => 3,
            "capture" or "cua_transport" => 2,
            "worker" => 1,
            _ => _state.Phase == "starting_worker" ? 1 : 0
        };
        _stepProgress.SetProgress(stepIndex, starting);

        _emptyAction.Text = _state.Phase == "needs_sign_in" ? "登录" : _state.Phase == "detached" ? "重新连接" : "启动桌面";
        _emptyAction.Symbol = _state.Phase == "needs_sign_in" ? AppIcon.LogIn : AppIcon.Play;
        _emptyAction.Enabled = !starting && !stopping && _state.Phase != "needs_setup";

        bool showSignIn = _showSignIn && !_state.Ready && !stopping;
        _emptyIconBadge.Visible = !showSignIn;
        _emptyTitle.Visible = !showSignIn;
        _emptySubtitle.Visible = !showSignIn;
        _empty.RowStyles[1].Height = showSignIn ? 0 : 68f * DeviceDpi / 96f;
        _loginPanel.Visible = showSignIn;
        bool showEmptyPrimary = !showSignIn && !coreReady && _state.Phase != "needs_setup";
        bool showEmptySecondary = !showSignIn && !coreReady && !starting && !stopping;
        _emptyAction.Visible = showEmptyPrimary;
        _emptySecondaryAction.Visible = showEmptySecondary;
        _emptyActionRow.Visible = showEmptyPrimary || showEmptySecondary;
        if (showEmptySecondary)
        {
            if (_state.Phase == "needs_setup")
            {
                _emptySecondaryAction.Symbol = AppIcon.Monitor;
                _emptySecondaryAction.Text = "打开后端管理";
                _emptySecondaryAction.Primary = true;
            }
            else if (_state.Phase == "error" || _state.ErrorCode is not null)
            {
                _emptySecondaryAction.Symbol = AppIcon.Info;
                _emptySecondaryAction.Text = "查看诊断";
                _emptySecondaryAction.Primary = false;
            }
            else
            {
                _emptySecondaryAction.Symbol = AppIcon.Config;
                _emptySecondaryAction.Text = "MCP 接入配置";
                _emptySecondaryAction.Primary = false;
            }
        }

        _emptyIconBadge.Invalidate();
        _loginPanel.UpdateState(starting, _state.ErrorCode is not null ? _state.Message : _credentialNotice);
        _empty.Visible = !_state.Ready;
        if (_empty.Visible) _empty.BringToFront();
        else if (coreReady) _coreRdp?.BringToFront();
        else _rdp?.BringToFront();

        bool stripVisible = coreMode && coreReady;
        if (_viewportStrip.Visible != stripVisible)
        {
            _viewportStrip.Visible = stripVisible;
            LayoutRdp();
        }
        if (stripVisible)
        {
            var shortId = _state.AgentId is string aid && aid.StartsWith("backdesk-", StringComparison.Ordinal) ? aid["backdesk-".Length..] : _state.AgentId ?? "";
            _contextLabel.Text = shortId + (_state.RemoteSessionId is int rsid ? " · 会话 " + rsid : "");
            if (_state.ViewOnly)
                _stripModePill.ApplyTone("只读观看 · AI 可操作", Theme.Green, Theme.GreenSoft, Theme.GreenBorder, Theme.Green);
            else
                _stripModePill.ApplyTone("人工接管中 · AI 已暂停", Theme.Blue, Theme.BlueSoft, Theme.BlueBorder, Theme.Blue);
            PositionStripButtons();
        }

        canvasFrame.Invalidate();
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
        var tip = _state.Ready && !supported ? "当前系统不支持画面放大"
            : _upscale.Selected ? "关闭等比放大（Ctrl+0）" : "等比放大画面，保持桌面分辨率（Ctrl+0）";
        _tips.SetToolTip(_upscale, tip);
        _upscale.Invalidate();
        if (_stripScale is not null)
        {
            _stripScale.Enabled = _upscale.Enabled;
            _stripScale.Selected = _upscale.Selected;
            _tips.SetToolTip(_stripScale, tip);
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
        if (Visible)
            ShowToast(_viewerSettings.AllowUpscaling ? "已开启等比画面放大" : "已恢复原始分辨率显示", ToastKind.Info);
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
            _narrowStrip.Bounds = new Rectangle(0, 0, 18, canvasFrame.Height);
            _narrowStrip.Visible = true;
            _narrowStrip.BringToFront();
        }
        else
        {
            _narrowStrip.Visible = false;
            _flyoutTimer.Stop();
            var w = Theme.Scale(this, 250);
            shell.ColumnStyles[0].Width = w;
            sidebarFrame.Width = w;
            sidebarFrame.Visible = true;
            sidebarFrame.BringToFront();
        }
    }

    private void ShowFlyout()
    {
        if (!_sidebarCollapsed) return;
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
        var centerY = _viewportStrip.Height / 2;
        _contextLabel.Location = new Point(Theme.Scale(this, 12), centerY - _contextLabel.Height / 2);
        _stripModePill.Location = new Point(_contextLabel.Right + Theme.Scale(this, 10), centerY - _stripModePill.Height / 2);

        if (_stripTake is null || _stripScale is null) return;
        int x = Math.Max(0, _viewportStrip.Width - Theme.Scale(this, 10));
        x -= _stripTake.Width;
        _stripTake.Location = new Point(Math.Max(0, x), centerY - _stripTake.Height / 2);
        x -= Theme.Scale(this, 6) + _stripScale.Width;
        _stripScale.Location = new Point(Math.Max(0, x), centerY - _stripScale.Height / 2);
    }

    private void ConfirmSidebarAction(string agentId, string action)
    {
        if (action == "stop")
        {
            var shortId = agentId.StartsWith("backdesk-", StringComparison.Ordinal) ? agentId["backdesk-".Length..] : agentId;
            if (!ConfirmDialog.Show(this, "结束桌面现场", $"确定结束桌面现场「{shortId}」吗？\n\n该桌面中正在运行的应用将被关闭，未保存的更改会丢失。", "结束桌面", "取消", destructive: true))
                return;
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
                ShowToast("AI 正在操作 Core 桌面，请稍候再接管", ToastKind.Warning);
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
        if (!viewOnly)
        {
            if (_state.Backend == "core") _coreRdp?.Focus(); else _rdp?.Focus();
            ShowToast("已进入人工接管模式（Ctrl+Shift+T 交还给 AI）", ToastKind.Info);
        }
        else
        {
            ShowToast("已交还控制权给 AI", ToastKind.Success);
        }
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
        {
            if (!ConfirmDialog.Show(this, "结束当前桌面", "确定要结束当前受管桌面吗？\n\n其中的应用将被关闭，未保存的工作会丢失，已保存到磁盘的文件将保留。", "结束桌面", "取消", destructive: true))
                return false;
        }
        var state = await StopDesktopAsync();
        return state.Phase == "stopped";
    }

    private void ShowConfiguration()
    {
        using var dialog = new McpConfigDialog();
        dialog.ShowDialog(this);
    }

    private void ShowBackendManager()
    {
        bool before = BackendSelection.Load().CoreSelected;
        using var dialog = new BackendManagerDialog();
        dialog.ShowDialog(this);
        bool after = BackendSelection.Load().CoreSelected;
        RefreshBackendBadge(after);
        if (after != before)
            ShowToast(after ? "已切换为 Core 后端，重新打开监视器以应用多工作区布局" : "已切换为 Child 后端，重新打开监视器以应用布局", ToastKind.Info);
    }

    private void ShowSettings()
    {
        RefreshSavedCredentials();
        using var dialog = new SettingsDialog(_settings, _hasSavedCredentials, ShowAbout);
        dialog.ShowDialog(this);
        if (dialog.CredentialsForgotten)
        {
            _hasSavedCredentials = false;
            _credentialNotice = null;
            _loginPanel.Remember = false;
        }
        if (dialog.Saved)
        {
            _settings = dialog.Result;
            ShowToast("偏好设置已保存", ToastKind.Success);
        }
    }

    private void ShowAbout()
    {
        using var dialog = new AboutDialog();
        dialog.ShowDialog(this);
    }

    private void ShowDiagnostics()
    {
        using var dialog = new DiagnosticsDialog(_state);
        dialog.ShowDialog(this);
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
