using System.Drawing.Drawing2D;
using System.Reflection;
using System.ComponentModel;

namespace BackDesk.UI;

internal static class Theme
{
    internal static readonly Color Background = Color.FromArgb(245, 247, 251);
    internal static readonly Color Surface = Color.White;
    internal static readonly Color Text = Color.FromArgb(25, 35, 52);
    internal static readonly Color Muted = Color.FromArgb(106, 119, 140);
    internal static readonly Color Border = Color.FromArgb(226, 232, 241);
    internal static readonly Color Blue = Color.FromArgb(37, 99, 235);
    internal static readonly Color Canvas = Color.FromArgb(16, 24, 39);
    internal static readonly Color Green = Color.FromArgb(16, 153, 112);
    internal static readonly Color Red = Color.FromArgb(210, 58, 69);
    internal static Icon Icon()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BackDesk.Icon")!;
        using var icon = new Icon(stream);
        return (Icon)icon.Clone();
    }
    internal static void Style(Form form, string title, Size size)
    {
        form.Text = title;
        form.Icon = Icon();
        form.Font = new Font("Microsoft YaHei UI", 9f);
        form.BackColor = Background;
        form.ForeColor = Text;
        form.ClientSize = size;
        form.StartPosition = FormStartPosition.CenterScreen;
        form.AutoScaleDimensions = new SizeF(96f, 96f);
        form.AutoScaleMode = AutoScaleMode.Dpi;
    }
    internal static Label Label(string text, float size = 9f, Color? color = null) => new()
    {
        Text = text, AutoSize = true, ForeColor = color ?? Text,
        Font = new Font("Microsoft YaHei UI", size), BackColor = Color.Transparent
    };
}

internal sealed class ActionButton : Button
{
    private AppIcon _symbol;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal AppIcon Symbol { get => _symbol; set { _symbol = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal bool Primary { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal bool Destructive { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal bool Selected { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal bool Quiet { get; set; }
    private bool _hover;
    private bool _pressed;

    internal ActionButton(AppIcon icon, string text, EventHandler clicked, bool primary = false)
    {
        Symbol = icon;
        Text = text;
        Primary = primary;
        Quiet = text.Length == 0;
        var initialTextWidth = text.Length == 0 ? 0 : TextRenderer.MeasureText(text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        var initialPadding = icon == AppIcon.None ? 32 : 56;
        Size = new Size(text.Length == 0 ? 32 : Math.Max(88, initialTextWidth + initialPadding), 32);
        MinimumSize = new Size(28, 24);
        Margin = new Padding(0, 0, 6, 0);
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        AccessibleName = text;
        AccessibleRole = AccessibleRole.PushButton;
        // Return promptly to UI Automation even when the handler opens a modal dialog.
        Click += (sender, args) => BeginInvoke(() => { if (!IsDisposed) clicked(sender, args); });
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) _pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) _pressed = true; Invalidate(); base.OnKeyDown(e); }
    protected override void OnKeyUp(KeyEventArgs e) { _pressed = false; Invalidate(); base.OnKeyUp(e); }
    protected override void OnTextChanged(EventArgs e) { if (Text.Length > 0) AccessibleName = Text; Invalidate(); base.OnTextChanged(e); }

    public override Size GetPreferredSize(Size proposedSize)
    {
        if (!AutoSize) return Size;
        int U(int value) => (int)Math.Round(value * DeviceDpi / 96f);
        int text = Text.Length == 0 ? 0 : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        var hasIcon = Symbol != AppIcon.None;
        return new Size(Text.Length == 0 ? U(32) : text + (hasIcon ? U(16 + 8 + 32) : U(32)), U(32));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int U(int value) => (int)Math.Round(value * DeviceDpi / 96f);
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Background);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        Color background = Primary ? (_pressed ? Color.FromArgb(30, 64, 175) : _hover ? Color.FromArgb(29, 78, 216) : Theme.Blue)
            : Selected ? Color.FromArgb(232, 240, 255)
            : _pressed ? Color.FromArgb(226, 232, 240)
            : _hover ? (Destructive ? Color.FromArgb(254, 242, 242) : Color.FromArgb(241, 245, 249))
            : Quiet ? Parent?.BackColor ?? Theme.Surface : Theme.Surface;
        Color foreground = !Enabled ? Color.FromArgb(156, 163, 175) : Primary ? Color.White : Destructive ? Theme.Red : Selected ? Theme.Blue : Theme.Text;
        if (!Enabled && Primary) background = Color.FromArgb(238, 242, 247);
        using var path = new GraphicsPath();
        int diameter = U(12);
        Rectangle box = new(0, 0, Width - 1, Height - 1);
        path.AddArc(box.Left, box.Top, diameter, diameter, 180, 90);
        path.AddArc(box.Right - diameter, box.Top, diameter, diameter, 270, 90);
        path.AddArc(box.Right - diameter, box.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(box.Left, box.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        using var brush = new SolidBrush(background);
        e.Graphics.FillPath(brush, path);
        if (!Primary && (!Quiet || Selected)) { using var pen = new Pen(Selected ? Color.FromArgb(191, 211, 255) : Theme.Border); e.Graphics.DrawPath(pen, path); }
        bool hasIcon = Symbol != AppIcon.None;
        int iconSize = hasIcon ? U(16) : 0, gap = Text.Length == 0 || !hasIcon ? 0 : U(8);
        int textWidth = Text.Length == 0 ? 0 : Math.Min(TextRenderer.MeasureText(e.Graphics, Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width, Math.Max(0, Width - U(24) - iconSize - gap));
        int left = (Width - iconSize - gap - textWidth) / 2;
        if (hasIcon) AppIcons.Draw(e.Graphics, Symbol, new Rectangle(left, (Height - iconSize) / 2, iconSize, iconSize), foreground);
        if (Text.Length > 0) TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(left + iconSize + gap, 0, textWidth, Height), foreground,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, new Rectangle(4, 4, Width - 8, Height - 8), foreground, background);
    }
}
