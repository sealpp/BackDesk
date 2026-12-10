using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;

namespace BackDesk.UI;

internal static class Theme
{
    internal static readonly Color Background = Color.FromArgb(244, 246, 250);
    internal static readonly Color Surface = Color.White;
    internal static readonly Color SurfaceSubtle = Color.FromArgb(248, 250, 252);
    internal static readonly Color SurfaceHover = Color.FromArgb(238, 242, 248);
    internal static readonly Color SurfaceActive = Color.FromArgb(226, 232, 240);
    internal static readonly Color Text = Color.FromArgb(15, 23, 42);
    internal static readonly Color TextSecondary = Color.FromArgb(71, 85, 105);
    internal static readonly Color Muted = Color.FromArgb(100, 116, 139);
    internal static readonly Color Border = Color.FromArgb(226, 232, 240);
    internal static readonly Color BorderStrong = Color.FromArgb(203, 213, 225);

    internal static readonly Color Blue = Color.FromArgb(37, 99, 235);
    internal static readonly Color BlueHover = Color.FromArgb(29, 78, 216);
    internal static readonly Color BluePressed = Color.FromArgb(30, 64, 175);
    internal static readonly Color BlueSoft = Color.FromArgb(239, 246, 255);
    internal static readonly Color BlueBorder = Color.FromArgb(191, 219, 254);

    internal static readonly Color Canvas = Color.FromArgb(15, 23, 42);
    internal static readonly Color CanvasElevated = Color.FromArgb(30, 41, 59);
    internal static readonly Color CanvasBorder = Color.FromArgb(51, 65, 85);
    internal static readonly Color CanvasHover = Color.FromArgb(41, 55, 78);
    internal static readonly Color CanvasText = Color.FromArgb(241, 245, 249);
    internal static readonly Color CanvasMuted = Color.FromArgb(148, 163, 184);

    internal static readonly Color Green = Color.FromArgb(5, 150, 105);
    internal static readonly Color GreenHover = Color.FromArgb(4, 120, 87);
    internal static readonly Color GreenSoft = Color.FromArgb(236, 253, 245);
    internal static readonly Color GreenBorder = Color.FromArgb(167, 243, 208);

    internal static readonly Color Amber = Color.FromArgb(217, 119, 6);
    internal static readonly Color AmberSoft = Color.FromArgb(255, 251, 235);
    internal static readonly Color AmberBorder = Color.FromArgb(253, 230, 138);

    internal static readonly Color Red = Color.FromArgb(220, 38, 38);
    internal static readonly Color RedHover = Color.FromArgb(185, 28, 28);
    internal static readonly Color RedSoft = Color.FromArgb(254, 242, 242);
    internal static readonly Color RedBorder = Color.FromArgb(254, 202, 202);

    private static readonly ConcurrentDictionary<(string Family, float Size, FontStyle Style), Font> FontCache = new();
    private static readonly string MonoFamily = ResolveMonoFamily();

    private static string ResolveMonoFamily()
    {
        try
        {
            using var installed = new System.Drawing.Text.InstalledFontCollection();
            foreach (var family in installed.Families)
                if (string.Equals(family.Name, "Cascadia Mono", StringComparison.OrdinalIgnoreCase))
                    return "Cascadia Mono";
        }
        catch { }
        return "Consolas";
    }

    internal static Font UiFont(float size = 9f, FontStyle style = FontStyle.Regular) =>
        FontCache.GetOrAdd(("Microsoft YaHei UI", size, style), key => new Font(key.Family, key.Size, key.Style));

    internal static Font MonoFont(float size = 9.5f, FontStyle style = FontStyle.Regular) =>
        FontCache.GetOrAdd((MonoFamily, size, style), key => new Font(key.Family, key.Size, key.Style));

    internal static int Scale(Control control, int px) => (int)Math.Round(px * control.DeviceDpi / 96f);
    internal static float ScaleF(Control control, float px) => px * control.DeviceDpi / 96f;

    internal static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }
        var r = Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2f);
        if (r <= 0.5f)
        {
            path.AddRectangle(bounds);
            return path;
        }
        var d = r * 2f;
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static Icon Icon()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BackDesk.Icon")!;
        using var icon = new Icon(stream);
        return (Icon)icon.Clone();
    }

    internal static void Style(Form form, string title, Size size, Color? captionColor = null)
    {
        form.Text = title;
        form.Icon = Icon();
        form.Font = UiFont(9f);
        form.BackColor = Background;
        form.ForeColor = Text;
        form.ClientSize = size;
        form.StartPosition = FormStartPosition.CenterScreen;
        form.AutoScaleDimensions = new SizeF(96f, 96f);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        ApplyChrome(form, captionColor ?? Surface);
    }

    internal static void ApplyChrome(Form form, Color? captionColor = null)
    {
        void Apply()
        {
            if (form.IsDisposed || !form.IsHandleCreated) return;
            var caption = ToColorRef(captionColor ?? Surface);
            var text = ToColorRef(Text);
            var border = ToColorRef(BorderStrong);
            TrySetDwmAttribute(form.Handle, 35, caption); // DWMWA_CAPTION_COLOR
            TrySetDwmAttribute(form.Handle, 36, text);    // DWMWA_TEXT_COLOR
            TrySetDwmAttribute(form.Handle, 34, border);  // DWMWA_BORDER_COLOR
        }
        if (form.IsHandleCreated) Apply();
        form.HandleCreated += (_, _) => Apply();
    }

    private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    private static void TrySetDwmAttribute(IntPtr hwnd, int attribute, int value)
    {
        try { _ = DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal static Label Label(string text, float size = 9f, Color? color = null, FontStyle style = FontStyle.Regular) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = color ?? Text,
        Font = UiFont(size, style),
        BackColor = Color.Transparent
    };
}

internal sealed class ActionButton : Button
{
    private AppIcon _symbol;
    private bool _primary;
    private bool _destructive;
    private bool _selected;
    private bool _quiet;
    private bool _subtle;
    private bool _success;
    private bool _darkSurface;
    private bool _pill;
    private int _cornerRadius = 7;
    private bool _hover;
    private bool _pressed;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal AppIcon Symbol { get => _symbol; set { if (_symbol == value) return; _symbol = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Primary { get => _primary; set { if (_primary == value) return; _primary = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Destructive { get => _destructive; set { if (_destructive == value) return; _destructive = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Quiet { get => _quiet; set { if (_quiet == value) return; _quiet = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Subtle { get => _subtle; set { if (_subtle == value) return; _subtle = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Success { get => _success; set { if (_success == value) return; _success = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool DarkSurface { get => _darkSurface; set { if (_darkSurface == value) return; _darkSurface = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Pill { get => _pill; set { if (_pill == value) return; _pill = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int CornerRadius { get => _cornerRadius; set { if (_cornerRadius == value) return; _cornerRadius = value; Invalidate(); } }

    internal ActionButton(AppIcon icon, string text, EventHandler clicked, bool primary = false)
    {
        Font = Theme.UiFont(9f);
        _symbol = icon;
        Text = text;
        _primary = primary;
        _quiet = text.Length == 0;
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
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) _pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) _pressed = true; Invalidate(); base.OnKeyDown(e); }
    protected override void OnKeyUp(KeyEventArgs e) { _pressed = false; Invalidate(); base.OnKeyUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnTextChanged(EventArgs e) { if (Text.Length > 0) AccessibleName = Text; Invalidate(); base.OnTextChanged(e); }

    public override Size GetPreferredSize(Size proposedSize)
    {
        if (!AutoSize) return Size;
        int U(int value) => Theme.Scale(this, value);
        int text = Text.Length == 0 ? 0 : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        var hasIcon = Symbol != AppIcon.None;
        return new Size(Text.Length == 0 ? U(32) : text + (hasIcon ? U(16 + 8 + 30) : U(32)), U(32));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int U(int value) => Theme.Scale(this, value);
        var g = e.Graphics;
        var parentBg = Parent?.BackColor ?? (DarkSurface ? Theme.Canvas : Theme.Background);
        g.Clear(parentBg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        ResolvePalette(parentBg, out var background, out var foreground, out var border);

        var inset = Focused && ShowFocusCues ? 1.5f : 0.5f;
        var box = new RectangleF(inset, inset, Math.Max(1f, Width - inset * 2f - 0.5f), Math.Max(1f, Height - inset * 2f - 0.5f));
        var radius = Pill ? box.Height / 2f : Theme.ScaleF(this, CornerRadius);

        using (var path = Theme.RoundedRect(box, radius))
        {
            using (var brush = new SolidBrush(background))
                g.FillPath(brush, path);
            if (border != Color.Transparent)
            {
                using var pen = new Pen(border, 1f);
                g.DrawPath(pen, path);
            }
            if (Focused && ShowFocusCues)
            {
                using var focusPen = new Pen(DarkSurface ? Color.FromArgb(147, 197, 253) : Theme.Blue, 1.5f);
                g.DrawPath(focusPen, path);
            }
        }

        bool hasIcon = Symbol != AppIcon.None;
        int iconSize = hasIcon ? U(15) : 0;
        int gap = Text.Length == 0 || !hasIcon ? 0 : U(7);
        int horizontalPad = U(20);
        int textWidth = Text.Length == 0
            ? 0
            : Math.Min(
                TextRenderer.MeasureText(g, Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width,
                Math.Max(0, Width - horizontalPad - iconSize - gap));
        int left = (Width - iconSize - gap - textWidth) / 2;

        if (hasIcon)
            AppIcons.Draw(g, Symbol, new Rectangle(left, (Height - iconSize) / 2, iconSize, iconSize), foreground);
        if (Text.Length > 0)
            TextRenderer.DrawText(g, Text, Font, new Rectangle(left + iconSize + gap, 0, textWidth, Height), foreground,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    private void ResolvePalette(Color parentBg, out Color background, out Color foreground, out Color border)
    {
        if (!Enabled)
        {
            if (DarkSurface)
            {
                background = Quiet ? parentBg : Color.FromArgb(30, 41, 59);
                foreground = Color.FromArgb(100, 116, 139);
                border = Quiet ? Color.Transparent : Theme.CanvasBorder;
            }
            else
            {
                background = Quiet ? parentBg : Theme.SurfaceSubtle;
                foreground = Color.FromArgb(148, 163, 184);
                border = Quiet ? Color.Transparent : Theme.Border;
            }
            return;
        }

        if (Success)
        {
            background = _pressed ? Theme.GreenHover : _hover ? Theme.GreenHover : Theme.Green;
            foreground = Color.White;
            border = Color.Transparent;
            return;
        }

        if (Primary)
        {
            if (Destructive)
            {
                background = _pressed ? Color.FromArgb(153, 27, 27) : _hover ? Theme.RedHover : Theme.Red;
                foreground = Color.White;
                border = Color.Transparent;
                return;
            }
            background = _pressed ? Theme.BluePressed : _hover ? Theme.BlueHover : Theme.Blue;
            foreground = Color.White;
            border = Color.Transparent;
            return;
        }

        if (DarkSurface)
        {
            if (Selected)
            {
                background = Color.FromArgb(37, 99, 235);
                foreground = Color.White;
                border = Color.FromArgb(96, 165, 250);
            }
            else if (_pressed)
            {
                background = Color.FromArgb(51, 65, 85);
                foreground = Theme.CanvasText;
                border = Quiet ? Color.Transparent : Theme.CanvasBorder;
            }
            else if (_hover)
            {
                background = Theme.CanvasHover;
                foreground = Destructive ? Color.FromArgb(252, 165, 165) : Theme.CanvasText;
                border = Quiet ? Color.Transparent : Color.FromArgb(71, 85, 105);
            }
            else
            {
                background = Quiet ? parentBg : Theme.CanvasElevated;
                foreground = Destructive ? Color.FromArgb(248, 113, 113) : Theme.CanvasText;
                border = Quiet ? Color.Transparent : Theme.CanvasBorder;
            }
            return;
        }

        if (Selected)
        {
            background = _pressed ? Color.FromArgb(219, 234, 254) : _hover ? Color.FromArgb(224, 237, 255) : Theme.BlueSoft;
            foreground = Theme.Blue;
            border = Theme.BlueBorder;
            return;
        }

        if (Destructive)
        {
            if (Quiet)
            {
                background = _pressed ? Color.FromArgb(254, 226, 226) : _hover ? Theme.RedSoft : parentBg;
                foreground = Theme.Red;
                border = _hover || _pressed ? Theme.RedBorder : Color.Transparent;
            }
            else
            {
                background = _pressed ? Color.FromArgb(254, 226, 226) : _hover ? Theme.RedSoft : Theme.Surface;
                foreground = Theme.Red;
                border = _hover || _pressed ? Theme.RedBorder : Color.FromArgb(252, 211, 211);
            }
            return;
        }

        if (Quiet)
        {
            background = _pressed ? Theme.SurfaceActive : _hover ? Theme.SurfaceHover : parentBg;
            foreground = _hover ? Theme.Text : Theme.TextSecondary;
            border = Color.Transparent;
            return;
        }

        if (Subtle)
        {
            background = _pressed ? Theme.SurfaceActive : _hover ? Theme.SurfaceHover : Theme.SurfaceSubtle;
            foreground = Theme.Text;
            border = _hover ? Theme.BorderStrong : Theme.Border;
            return;
        }

        background = _pressed ? Theme.SurfaceActive : _hover ? Theme.SurfaceSubtle : Theme.Surface;
        foreground = Theme.Text;
        border = _hover || _pressed ? Theme.BorderStrong : Theme.Border;
    }
}
