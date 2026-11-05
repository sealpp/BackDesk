using BackDesk.Runtime;

namespace BackDesk.UI;

internal sealed class SignInPanel : UserControl
{
    private readonly TextBox _password = new()
    {
        UseSystemPasswordChar = true, MaxLength = CredentialStore.MaximumPasswordLength,
        Dock = DockStyle.Fill, AccessibleName = "账户密码", Font = new Font("Microsoft YaHei UI", 11f),
        Margin = new Padding(0, 5, 0, 5)
    };
    private readonly CheckBox _remember = new() { Text = "记住密码并自动登录", AutoSize = true, Margin = new Padding(0, 10, 0, 8) };
    private readonly Label _message = Theme.Label("", 8.5f, Theme.Red);
    private readonly ActionButton _login;

    internal event Action? LoginRequested;
    internal event Action? CancelRequested;

    internal SignInPanel()
    {
        AutoScaleMode = AutoScaleMode.Inherit;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Surface;
        Padding = new Padding(22, 18, 22, 18);
        Margin = new Padding(0, 8, 0, 8);
        var content = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 7, Dock = DockStyle.Fill, Width = 352, Margin = Padding.Empty };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 352));
        var account = Theme.Label("使用当前 Windows 账户登录", 9f, Theme.Muted);
        account.Margin = new Padding(0, 0, 0, 14);
        var label = Theme.Label("账户密码"); label.Margin = Padding.Empty;
        var hint = Theme.Label("请输入账户密码，PIN 不适用于此处。", 8.5f, Theme.Muted);
        hint.Margin = new Padding(0, 2, 0, 0);
        _message.MaximumSize = new Size(352, 0);
        _message.Margin = new Padding(0, 0, 0, 10);
        _message.Visible = false;
        var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty };
        _login = new ActionButton(AppIcon.LogIn, "登录", (_, _) => LoginRequested?.Invoke(), true) { Width = 110, Margin = new Padding(0, 0, 8, 0) };
        var cancel = new ActionButton(AppIcon.Close, "取消", (_, _) => CancelRequested?.Invoke()) { Width = 96, Margin = Padding.Empty };
        buttons.Controls.AddRange([_login, cancel]);
        content.Controls.Add(account, 0, 0);
        content.Controls.Add(label, 0, 1);
        content.Controls.Add(_password, 0, 2);
        content.Controls.Add(hint, 0, 3);
        content.Controls.Add(_remember, 0, 4);
        content.Controls.Add(_message, 0, 5);
        content.Controls.Add(buttons, 0, 6);
        Controls.Add(content);
        _password.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _login.Enabled) { e.SuppressKeyPress = true; LoginRequested?.Invoke(); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; CancelRequested?.Invoke(); }
        };
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Remember { get => _remember.Checked; set => _remember.Checked = value; }
    internal void FocusPassword() => _password.Focus();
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
        _login.Text = busy ? "登录中" : "登录";
        _message.Text = message ?? "";
        _message.Visible = !string.IsNullOrEmpty(message);
    }
}
