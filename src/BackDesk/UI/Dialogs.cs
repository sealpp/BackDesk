using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Encodings.Web;
using System.Text.Json;
using BackDesk.Runtime;

namespace BackDesk.UI;

internal sealed class McpConfigDialog : Form
{
    private readonly SegmentedControl _format = new() { Height = 34, Width = 300 };
    private readonly Label _hint = Theme.Label("", 8.5f, Theme.Muted);
    private readonly TextBox _code;
    private readonly ActionButton _copy;
    private readonly System.Windows.Forms.Timer _copyFeedback = new() { Interval = 2200 };

    internal McpConfigDialog()
    {
        SuspendLayout();
        Theme.Style(this, "MCP 接入配置", new Size(650, 430), Theme.Background);
        MinimumSize = new Size(540, 370);
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(20, 18, 20, 18),
            BackColor = Theme.Background
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 0, 12) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var title = Theme.Label("接入 AI 客户端", 11.5f, Theme.Text, FontStyle.Bold);
        var desc = Theme.Label("复制下方 stdio MCP 配置并粘贴到 AI 客户端配置文件中，即可按需拉起并操作 BackDesk 桌面。", 8.75f, Theme.TextSecondary);
        desc.MaximumSize = new Size(590, 0);
        desc.Margin = new Padding(0, 4, 0, 0);
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(desc, 0, 1);

        var switchRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 12) };
        switchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        switchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _format.SetItems("Codex (TOML)", "通用客户端 (JSON)");
        _format.Margin = Padding.Empty;
        _hint.Anchor = AnchorStyles.Left;
        _hint.Margin = new Padding(14, 0, 0, 0);
        switchRow.Controls.Add(_format, 0, 0);
        switchRow.Controls.Add(_hint, 1, 0);

        var codeCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.Canvas,
            BorderColor = Theme.CanvasBorder,
            CornerRadius = 10,
            Padding = new Padding(14, 12, 14, 12),
            Margin = Padding.Empty
        };
        _code = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = Theme.MonoFont(9.5f),
            BackColor = Theme.Canvas,
            ForeColor = Theme.CanvasText,
            BorderStyle = BorderStyle.None
        };
        codeCard.Controls.Add(_code);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 12, 0, 0),
            Margin = Padding.Empty
        };
        _copy = new ActionButton(AppIcon.Copy, "复制配置", (_, _) => CopyCode(), primary: true) { AutoSize = true, Margin = Padding.Empty };
        var close = new ActionButton(AppIcon.Close, "关闭", (_, _) => Close()) { AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
        footer.Controls.Add(_copy);
        footer.Controls.Add(close);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(switchRow, 0, 1);
        root.Controls.Add(codeCard, 0, 2);
        root.Controls.Add(footer, 0, 3);
        Controls.Add(root);

        _format.SelectedIndexChanged += (_, _) => RefreshContent();
        _copyFeedback.Tick += (_, _) =>
        {
            _copyFeedback.Stop();
            _copy.Success = false;
            _copy.Text = "复制配置";
        };
        RefreshContent();
        CancelButton = close;
        Shown += (_, _) => { _code.SelectionStart = 0; _code.SelectionLength = 0; _copy.Focus(); };
        ResumeLayout(true);
    }

    private void RefreshContent()
    {
        bool isToml = _format.SelectedIndex == 0;
        _code.Text = Program.Configuration(isToml).Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        _code.SelectionStart = 0;
        _code.SelectionLength = 0;
        _hint.Text = isToml ? "适用于 Codex（~/.codex/config.toml）" : "适用于 Claude Desktop、Cursor、Windsurf 等客户端";
    }

    private void CopyCode()
    {
        if (string.IsNullOrEmpty(_code.Text)) return;
        Clipboard.SetText(_code.Text);
        _copy.Success = true;
        _copy.Text = "已复制";
        _copyFeedback.Stop();
        _copyFeedback.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _copyFeedback.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class SettingsDialog : Form
{
    private readonly SegmentedControl _resolution = new() { Height = 34, Dock = DockStyle.Fill };
    private readonly ToggleSwitch _clipboard = new() { Text = "共享剪贴板", AutoSize = true };
    private readonly ToggleSwitch _audio = new() { Text = "播放桌面声音", AutoSize = true };
    private readonly ToggleSwitch _skipStartup = new() { Text = "跳过常规自启动程序", AutoSize = true };
    private readonly ToggleSwitch _preferSystemIme = new() { Text = "优先使用系统输入法", AutoSize = true };
    private readonly StatusPill _credStatus = new();
    private readonly ActionButton _forget;
    private readonly Label _credNote = Theme.Label("忘记凭据后，下次连接可能需要重新输入账户密码。", 8.25f, Theme.Muted);

    internal DesktopSettings Result { get; private set; }
    internal bool Saved { get; private set; }
    internal bool CredentialsForgotten { get; private set; }

    internal SettingsDialog(DesktopSettings current, bool hasSavedCredentials, Action openAbout)
    {
        Result = current;
        SuspendLayout();
        Theme.Style(this, "偏好设置", new Size(580, 650), Theme.Background);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(20, 18, 20, 16),
            BackColor = Theme.Background
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Card 1: Display & Interaction
        var displayCard = CreateSectionCard("显示与交互", out var displayBody);
        var resLabel = Theme.Label("目标桌面分辨率", 8.75f, Theme.TextSecondary, FontStyle.Bold);
        resLabel.Margin = new Padding(0, 0, 0, 6);
        _resolution.SetItems("1280 × 720 (HD)", "1600 × 900 (HD+)", "1920 × 1080 (FHD)");
        _resolution.SelectedIndex = current.Width == 1280 ? 0 : current.Width == 1920 ? 2 : 1;
        _resolution.Margin = new Padding(0, 0, 0, 14);

        _clipboard.Checked = current.ShareClipboard;
        _audio.Checked = current.Audio;

        displayBody.Controls.Add(resLabel, 0, 0);
        displayBody.Controls.Add(_resolution, 0, 1);
        displayBody.Controls.Add(CreateToggleRow(_clipboard, "允许主桌面与子桌面双向共享文本与图片剪贴板"), 0, 2);
        displayBody.Controls.Add(CreateToggleRow(_audio, "将子桌面内应用的音频重定向到本机扬声器"), 0, 3);

        // Card 2: Startup optimization
        var startupCard = CreateSectionCard("子桌面启动优化", out var startupBody);
        _skipStartup.Checked = current.SkipStartupApps;
        _preferSystemIme.Checked = current.PreferSystemInputMethod;
        startupBody.Controls.Add(CreateToggleRow(_skipStartup, "新建子桌面时尽量跳过 Explorer 常规自启动软件，减少干扰"), 0, 0);
        startupBody.Controls.Add(CreateToggleRow(_preferSystemIme, "初始化时优先选择当前语言的 Windows 系统输入法"), 0, 1);

        // Card 3: Credentials
        var credCard = CreateSectionCard("登录凭据", out var credBody);
        var credRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 6) };
        credRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        credRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _credStatus.Anchor = AnchorStyles.Left;
        UpdateCredentialBadge(hasSavedCredentials);
        _forget = new ActionButton(AppIcon.Delete, "忘记密码", (_, _) => ForgetCredentials())
        {
            Destructive = true,
            AutoSize = true,
            Enabled = hasSavedCredentials,
            Margin = Padding.Empty
        };
        credRow.Controls.Add(_credStatus, 0, 0);
        credRow.Controls.Add(_forget, 1, 0);
        _credNote.Margin = Padding.Empty;
        credBody.Controls.Add(credRow, 0, 0);
        credBody.Controls.Add(_credNote, 0, 1);

        // Note
        var note = Theme.Label("显示分辨率与启动优化设置将在下次新建或连接桌面时生效。", 8.25f, Theme.Muted);
        note.Margin = new Padding(4, 6, 0, 0);

        // Footer
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 8, 0, 0), Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var about = new ActionButton(AppIcon.Info, "关于 BackDesk", (_, _) => openAbout()) { Quiet = true, AutoSize = true, Margin = Padding.Empty };
        var rightButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = Padding.Empty };
        var save = new ActionButton(AppIcon.Save, "保存设置", (_, _) =>
        {
            var dims = _resolution.SelectedIndex switch { 0 => (1280, 720), 2 => (1920, 1080), _ => (1600, 900) };
            Result = Result with
            {
                Width = dims.Item1,
                Height = dims.Item2,
                ShareClipboard = _clipboard.Checked,
                Audio = _audio.Checked,
                SkipStartupApps = _skipStartup.Checked,
                PreferSystemInputMethod = _preferSystemIme.Checked
            };
            Result.Save();
            Saved = true;
            DialogResult = DialogResult.OK;
            Close();
        }, primary: true) { AutoSize = true, Margin = Padding.Empty };
        var cancel = new ActionButton(AppIcon.Close, "取消", (_, _) => Close()) { AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
        rightButtons.Controls.Add(save);
        rightButtons.Controls.Add(cancel);

        footer.Controls.Add(about, 0, 0);
        footer.Controls.Add(rightButtons, 1, 0);

        root.Controls.Add(displayCard, 0, 0);
        root.Controls.Add(startupCard, 0, 1);
        root.Controls.Add(credCard, 0, 2);
        root.Controls.Add(note, 0, 3);
        root.Controls.Add(footer, 0, 4);
        Controls.Add(root);

        AcceptButton = save;
        CancelButton = cancel;
        ResumeLayout(true);
    }

    private void UpdateCredentialBadge(bool saved)
    {
        if (saved)
            _credStatus.ApplyTone("已记住登录凭据", Theme.Green, Theme.GreenSoft, Theme.GreenBorder, Theme.Green);
        else
            _credStatus.ApplyTone("未保存凭据", Theme.Muted, Theme.SurfaceHover, Theme.Border, Theme.Muted);
    }

    private void ForgetCredentials()
    {
        try
        {
            CredentialStore.Forget(Paths.Channel);
            CredentialsForgotten = true;
            UpdateCredentialBadge(false);
            _forget.Enabled = false;
            _credNote.ForeColor = Theme.Green;
            _credNote.Text = "已从 Windows 凭据管理器中清除保存的密码。";
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            _credNote.ForeColor = Theme.Red;
            _credNote.Text = "未能忘记密码，请稍后重试。";
            Log.Error("credential forget", error);
        }
    }

    private static RoundedCardPanel CreateSectionCard(string title, out TableLayoutPanel body)
    {
        var card = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10)
        };
        var outer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Margin = Padding.Empty
        };
        outer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var heading = Theme.Label(title, 9.25f, Theme.Text, FontStyle.Bold);
        heading.Margin = new Padding(0, 0, 0, 10);
        body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Margin = Padding.Empty
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        outer.Controls.Add(heading, 0, 0);
        outer.Controls.Add(body, 0, 1);
        card.Controls.Add(outer);
        return card;
    }

    private static Control CreateToggleRow(ToggleSwitch toggle, string description)
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0, 0, 0, 8)
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        toggle.Margin = Padding.Empty;
        toggle.Font = Theme.UiFont(9f, FontStyle.Bold);
        var desc = Theme.Label(description, 8.25f, Theme.Muted);
        desc.Margin = new Padding(46, 2, 0, 0);
        panel.Controls.Add(toggle, 0, 0);
        panel.Controls.Add(desc, 0, 1);
        return panel;
    }
}

internal sealed class DiagnosticsDialog : Form
{
    private readonly ActionButton _copy;
    private readonly System.Windows.Forms.Timer _copyTimer = new() { Interval = 2200 };

    internal DiagnosticsDialog(DesktopState state)
    {
        SuspendLayout();
        Theme.Style(this, "运行诊断", new Size(680, 500), Theme.Background);
        MinimumSize = new Size(560, 420);
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(18, 16, 18, 16),
            BackColor = Theme.Background
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Summary card (2x3)
        var summaryCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            CornerRadius = 10,
            Padding = new Padding(14, 12, 14, 12),
            Margin = new Padding(0, 0, 0, 12),
            AccentColor = state.ErrorCode is not null ? Theme.Red : state.Ready ? Theme.Green : Theme.Blue,
            AccentTop = false
        };
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 2, Margin = new Padding(6, 0, 0, 0) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.4f));

        var sessionText = state.Backend == "core"
            ? (state.RemoteSessionId is int rsid ? $"会话 {rsid}" : "未分配")
            : (state.ChildSessionId is uint csid ? $"子会话 {csid}" : "未创建");

        grid.Controls.Add(Metric("当前阶段", state.Phase, state.Ready ? Theme.Green : state.ErrorCode is not null ? Theme.Red : Theme.Text), 0, 0);
        grid.Controls.Add(Metric("后端模式", state.Backend == "core" ? "Core · 独立桌面" : "Child · 子桌面", Theme.Blue), 1, 0);
        grid.Controls.Add(Metric("错误码", state.ErrorCode ?? "无异常", state.ErrorCode is not null ? Theme.Red : Theme.Green), 2, 0);
        grid.Controls.Add(Metric("会话状态", sessionText, Theme.Text), 0, 1);
        grid.Controls.Add(Metric("Host PID", state.HostPid.ToString(), Theme.Text), 1, 1);
        grid.Controls.Add(Metric("驱动版本", "v" + state.DriverVersion, Theme.TextSecondary), 2, 1);
        summaryCard.Controls.Add(grid);

        // JSON panel
        var jsonText = JsonSerializer.Serialize(state, new JsonSerializerOptions(Paths.Json)
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }).Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        var jsonCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.Canvas,
            BorderColor = Theme.CanvasBorder,
            CornerRadius = 10,
            Padding = new Padding(14, 12, 14, 12),
            Margin = Padding.Empty
        };
        var textBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = Theme.MonoFont(9.25f),
            BorderStyle = BorderStyle.None,
            BackColor = Theme.Canvas,
            ForeColor = Theme.CanvasText,
            Text = jsonText
        };
        jsonCard.Controls.Add(textBox);

        // Footer
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 12, 0, 0),
            Margin = Padding.Empty
        };
        var close = new ActionButton(AppIcon.Close, "关闭", (_, _) => Close()) { AutoSize = true, Margin = Padding.Empty };
        _copy = new ActionButton(AppIcon.Copy, "复制诊断信息", (_, _) => CopyDiagnostics(jsonText), primary: true) { AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
        var logs = new ActionButton(AppIcon.Folder, "打开日志目录", (_, _) =>
        {
            Directory.CreateDirectory(Paths.StateDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", Paths.StateDirectory) { UseShellExecute = true });
        }) { AutoSize = true, Margin = new Padding(0, 0, 8, 0) };

        footer.Controls.Add(close);
        footer.Controls.Add(_copy);
        footer.Controls.Add(logs);

        root.Controls.Add(summaryCard, 0, 0);
        root.Controls.Add(jsonCard, 0, 1);
        root.Controls.Add(footer, 0, 2);
        Controls.Add(root);

        _copyTimer.Tick += (_, _) =>
        {
            _copyTimer.Stop();
            _copy.Success = false;
            _copy.Text = "复制诊断信息";
        };
        CancelButton = close;
        Shown += (_, _) => { textBox.SelectionStart = 0; textBox.SelectionLength = 0; _copy.Focus(); };
        ResumeLayout(true);
    }

    private void CopyDiagnostics(string jsonText)
    {
        Clipboard.SetText(jsonText);
        _copy.Success = true;
        _copy.Text = "已复制";
        _copyTimer.Stop();
        _copyTimer.Start();
    }

    private static Control Metric(string label, string value, Color valueColor)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 8, 6) };
        var k = Theme.Label(label, 8f, Theme.Muted);
        var v = Theme.Label(value, 9.5f, valueColor, FontStyle.Bold);
        v.Margin = new Padding(0, 2, 0, 0);
        panel.Controls.Add(k, 0, 0);
        panel.Controls.Add(v, 0, 1);
        return panel;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _copyTimer.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class AboutDialog : Form
{
    private readonly ActionButton _copy;
    private readonly System.Windows.Forms.Timer _copyTimer = new() { Interval = 2200 };

    internal AboutDialog()
    {
        SuspendLayout();
        Theme.Style(this, "关于 BackDesk", new Size(460, 320), Theme.Background);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(20, 18, 20, 16),
            BackColor = Theme.Background
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var card = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            CornerRadius = 12,
            Padding = new Padding(22, 20, 22, 18),
            Margin = Padding.Empty
        };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var top = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 0, 0, 14) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var logo = new PictureBox
        {
            Image = Icon!.ToBitmap(),
            Size = new Size(46, 46),
            SizeMode = PictureBoxSizeMode.Zoom,
            Margin = new Padding(0, 2, 12, 0)
        };
        var title = Theme.Label("BackDesk", 14.5f, Theme.Text, FontStyle.Bold);
        var verPill = new StatusPill { Margin = new Padding(0, 4, 0, 0) };
        verPill.ApplyTone("v" + BuildInfo.Version, Theme.Blue, Theme.BlueSoft, Theme.BlueBorder, Theme.Blue);

        top.Controls.Add(logo, 0, 0);
        top.SetRowSpan(logo, 2);
        top.Controls.Add(title, 1, 0);
        top.Controls.Add(verPill, 1, 1);

        var tagline = Theme.Label("给 AI 一张 Windows 桌面，把你的桌面留给自己。", 9.5f, Theme.Text);
        tagline.Margin = new Padding(0, 0, 0, 8);

        var sub = Theme.Label("后台工作，随时可见；需要你时，随时接管。", 8.75f, Theme.TextSecondary);
        sub.Margin = Padding.Empty;

        var meta = Theme.Label($"seal++ · AGPL-3.0-only · Cua Driver v{DriverDeployment.Lock.Version}", 8.25f, Theme.Muted);
        meta.Margin = new Padding(0, 10, 0, 0);

        layout.Controls.Add(top, 0, 0);
        layout.Controls.Add(tagline, 0, 1);
        layout.Controls.Add(sub, 0, 2);
        layout.Controls.Add(meta, 0, 3);
        card.Controls.Add(layout);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 12, 0, 0),
            Margin = Padding.Empty
        };
        var close = new ActionButton(AppIcon.Close, "关闭", (_, _) => Close(), primary: true) { AutoSize = true, Margin = Padding.Empty };
        _copy = new ActionButton(AppIcon.Copy, "复制版本信息", (_, _) => CopyVersion()) { AutoSize = true, Margin = new Padding(0, 0, 8, 0) };

        footer.Controls.Add(close);
        footer.Controls.Add(_copy);

        root.Controls.Add(card, 0, 0);
        root.Controls.Add(footer, 0, 1);
        Controls.Add(root);

        _copyTimer.Tick += (_, _) =>
        {
            _copyTimer.Stop();
            _copy.Success = false;
            _copy.Text = "复制版本信息";
        };
        CancelButton = close;
        ResumeLayout(true);
    }

    private void CopyVersion()
    {
        Clipboard.SetText($"BackDesk {BuildInfo.Version} (Cua Driver {DriverDeployment.Lock.Version}, {Environment.OSVersion.VersionString})");
        _copy.Success = true;
        _copy.Text = "已复制";
        _copyTimer.Stop();
        _copyTimer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _copyTimer.Dispose();
        base.Dispose(disposing);
    }
}
