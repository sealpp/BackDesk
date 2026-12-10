using System.ComponentModel;
using System.Drawing.Drawing2D;
using BackDesk.Runtime;

namespace BackDesk.UI;

internal sealed class SignInPanel : UserControl
{
    private readonly ModernTextBox _password = new()
    {
        UseSystemPasswordChar = true,
        ShowPasswordToggle = true,
        MaxLength = CredentialStore.MaximumPasswordLength,
        PlaceholderText = "输入当前 Windows 账户密码",
        InputAccessibleName = "账户密码",
        Dock = DockStyle.Fill,
        Height = 38,
        Margin = new Padding(0, 6, 0, 4)
    };
    private readonly ToggleSwitch _remember = new()
    {
        Text = "记住密码并自动登录",
        AutoSize = true,
        Margin = new Padding(0, 10, 0, 10)
    };
    private readonly RoundedCardPanel _errorBanner = new()
    {
        FillColor = Theme.RedSoft,
        BorderColor = Theme.RedBorder,
        CornerRadius = 7,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Dock = DockStyle.Fill,
        Padding = new Padding(10, 8, 10, 8),
        Margin = new Padding(0, 0, 0, 12),
        Visible = false
    };
    private readonly Label _message = Theme.Label("", 8.5f, Theme.Red);
    private readonly ActionButton _login;
    private readonly ActionButton _cancel;

    internal event Action? LoginRequested;
    internal event Action? CancelRequested;

    internal SignInPanel()
    {
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.Inherit;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Surface;
        Padding = new Padding(26, 22, 26, 22);
        Margin = new Padding(0, 8, 0, 8);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);

        var content = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 7,
            Dock = DockStyle.Fill,
            Width = 368,
            Margin = Padding.Empty,
            BackColor = Theme.Surface
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 368));

        var header = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 2,
            Margin = new Padding(0, 0, 0, 16),
            BackColor = Theme.Surface
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 44));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var iconBadge = new Panel { Size = new Size(34, 34), Margin = new Padding(0, 2, 10, 0), BackColor = Theme.Surface };
        iconBadge.Paint += (_, pe) =>
        {
            pe.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(Theme.BlueSoft);
            pe.Graphics.FillEllipse(bg, 0, 0, iconBadge.Width - 1, iconBadge.Height - 1);
            var iconSize = Theme.Scale(iconBadge, 16);
            AppIcons.Draw(pe.Graphics, AppIcon.LogIn,
                new Rectangle((iconBadge.Width - iconSize) / 2, (iconBadge.Height - iconSize) / 2, iconSize, iconSize),
                Theme.Blue);
        };

        var title = Theme.Label("登录 Windows 子桌面", 11f, Theme.Text, FontStyle.Bold);
        title.Margin = Padding.Empty;
        var accountName = string.IsNullOrWhiteSpace(Environment.UserName)
            ? "使用当前 Windows 账户"
            : $"{Environment.UserDomainName}\\{Environment.UserName}";
        var account = Theme.Label(accountName, 8.5f, Theme.Muted);
        account.Margin = new Padding(0, 2, 0, 0);

        header.Controls.Add(iconBadge, 0, 0);
        header.SetRowSpan(iconBadge, 2);
        header.Controls.Add(title, 1, 0);
        header.Controls.Add(account, 1, 1);

        var label = Theme.Label("账户密码", 8.75f, Theme.Text, FontStyle.Bold);
        label.Margin = Padding.Empty;

        var hint = Theme.Label("请输入 Windows 账户密码，PIN 码不适用于此处。", 8.25f, Theme.Muted);
        hint.Margin = new Padding(0, 2, 0, 2);

        _message.MaximumSize = new Size(340, 0);
        _message.Dock = DockStyle.Fill;
        _message.Margin = Padding.Empty;
        _errorBanner.Controls.Add(_message);

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 4, 0, 0)
        };
        _login = new ActionButton(AppIcon.LogIn, "登录", (_, _) => LoginRequested?.Invoke(), true) { Width = 116, Height = 34, Margin = Padding.Empty };
        _cancel = new ActionButton(AppIcon.Close, "取消", (_, _) => CancelRequested?.Invoke()) { Width = 92, Height = 34, Margin = new Padding(0, 0, 8, 0) };
        buttons.Controls.AddRange([_login, _cancel]);

        content.Controls.Add(header, 0, 0);
        content.Controls.Add(label, 0, 1);
        content.Controls.Add(_password, 0, 2);
        content.Controls.Add(hint, 0, 3);
        content.Controls.Add(_remember, 0, 4);
        content.Controls.Add(_errorBanner, 0, 5);
        content.Controls.Add(buttons, 0, 6);
        Controls.Add(content);

        _password.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _login.Enabled) { e.SuppressKeyPress = true; LoginRequested?.Invoke(); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; CancelRequested?.Invoke(); }
        };
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 2f), Math.Max(1f, Height - 2f));
        using var path = Theme.RoundedRect(rect, Theme.ScaleF(this, 12f));
        using (var bg = new SolidBrush(Theme.Surface))
            g.FillPath(bg, path);
        using var border = new Pen(Theme.Border, 1f);
        g.DrawPath(border, path);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Remember { get => _remember.Checked; set => _remember.Checked = value; }

    internal void FocusPassword() => _password.FocusInput();
    internal void ClearPassword() => _password.Clear();

    internal LoginCredentials TakeCredentials(LoginAccount account)
    {
        try { return LoginCredentials.FromText(account, _password.Text, Remember); }
        finally { _password.Clear(); }
    }

    internal void UpdateState(bool busy, string? message)
    {
        _password.Enabled = !busy;
        _remember.Enabled = !busy;
        _login.Enabled = !busy;
        _login.Text = busy ? "登录中…" : "登录";
        _message.Text = message ?? "";
        _errorBanner.Visible = !string.IsNullOrEmpty(message);
    }
}
