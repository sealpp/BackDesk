using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing.Drawing2D;

namespace BackDesk.UI;

internal sealed class RoundedCardPanel : Panel
{
    private int _cornerRadius = 10;
    private Color _fillColor = Theme.Surface;
    private Color _borderColor = Theme.Border;
    private Color _accentColor = Color.Transparent;
    private bool _accentTop;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int CornerRadius { get => _cornerRadius; set { _cornerRadius = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color FillColor { get => _fillColor; set { _fillColor = value; BackColor = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color BorderColor { get => _borderColor; set { _borderColor = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color AccentColor { get => _accentColor; set { _accentColor = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool AccentTop { get => _accentTop; set { _accentTop = value; Invalidate(); } }

    internal RoundedCardPanel()
    {
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 2f), Math.Max(1f, Height - 2f));
        var radius = Theme.ScaleF(this, CornerRadius);
        using var path = Theme.RoundedRect(rect, radius);
        using (var fill = new SolidBrush(FillColor))
            g.FillPath(fill, path);

        if (AccentColor != Color.Transparent)
        {
            var state = g.Save();
            g.SetClip(path);
            using var accentBrush = new SolidBrush(AccentColor);
            if (AccentTop)
                g.FillRectangle(accentBrush, rect.Left, rect.Top, rect.Width, Theme.ScaleF(this, 3f));
            else
                g.FillRectangle(accentBrush, rect.Left, rect.Top, Theme.ScaleF(this, 3.5f), rect.Height);
            g.Restore(state);
        }

        if (BorderColor != Color.Transparent)
        {
            using var pen = new Pen(BorderColor, 1f);
            g.DrawPath(pen, path);
        }
    }
}

internal sealed class StatusPill : Control
{
    private Color _dotColor = Color.Transparent;
    private Color _fillColor = Theme.SurfaceSubtle;
    private Color _borderColor = Theme.Border;
    private Color _textColor = Theme.TextSecondary;
    private bool _clickable;
    private bool _hover;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color DotColor { get => _dotColor; set { if (_dotColor == value) return; _dotColor = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color FillColor { get => _fillColor; set { if (_fillColor == value) return; _fillColor = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color BorderColor { get => _borderColor; set { if (_borderColor == value) return; _borderColor = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color TextColor { get => _textColor; set { if (_textColor == value) return; _textColor = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Clickable
    {
        get => _clickable;
        set
        {
            _clickable = value;
            Cursor = value ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    internal StatusPill()
    {
        Font = Theme.UiFont(8.25f, FontStyle.Bold);
        AutoSize = true;
        Height = 24;
        Margin = Padding.Empty;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    internal void ApplyTone(string text, Color dot, Color fill, Color border, Color foreground)
    {
        bool sizeChanged = !string.Equals(Text, text, StringComparison.Ordinal) || (_dotColor == Color.Transparent) != (dot == Color.Transparent);
        _dotColor = dot;
        _fillColor = fill;
        _borderColor = border;
        _textColor = foreground;
        Text = text;
        if (sizeChanged && AutoSize) Size = GetPreferredSize(Size.Empty);
        Invalidate();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        AccessibleName = Text;
        if (AutoSize) Size = GetPreferredSize(Size.Empty);
        Invalidate();
        base.OnTextChanged(e);
    }

    protected override void OnMouseEnter(EventArgs e) { if (Clickable) { _hover = true; Invalidate(); } base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { if (_hover) { _hover = false; Invalidate(); } base.OnMouseLeave(e); }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int U(int v) => Theme.Scale(this, v);
        var textWidth = Text.Length == 0 ? 0 : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        var hasDot = DotColor != Color.Transparent;
        var dotExtra = hasDot ? U(7 + 6) : 0;
        return new Size(Math.Max(U(24), textWidth + dotExtra + U(20)), U(24));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 2f), Math.Max(1f, Height - 2f));
        var radius = rect.Height / 2f;
        var fill = _hover && Clickable ? ControlPaint.Dark(FillColor, 0.03f) : FillColor;
        using (var path = Theme.RoundedRect(rect, radius))
        {
            using (var brush = new SolidBrush(fill))
                g.FillPath(brush, path);
            if (BorderColor != Color.Transparent)
            {
                using var pen = new Pen(BorderColor, 1f);
                g.DrawPath(pen, path);
            }
        }
        int U(int v) => Theme.Scale(this, v);
        var x = U(10);
        if (DotColor != Color.Transparent)
        {
            var dot = U(7);
            using var dotBrush = new SolidBrush(DotColor);
            g.FillEllipse(dotBrush, x, (Height - dot) / 2f, dot, dot);
            x += dot + U(6);
        }
        if (Text.Length > 0)
        {
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Math.Max(0, Width - x - U(8)), Height), TextColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }
}

internal sealed class ToggleSwitch : CheckBox
{
    private bool _hover;

    internal ToggleSwitch()
    {
        Font = Theme.UiFont(9f);
        ForeColor = Theme.Text;
        Cursor = Cursors.Hand;
        AutoSize = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int U(int v) => Theme.Scale(this, v);
        var trackW = U(38);
        var trackH = U(22);
        if (string.IsNullOrEmpty(Text)) return new Size(trackW + U(4), trackH + U(4));
        var textSize = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        return new Size(trackW + U(10) + textSize.Width + U(4), Math.Max(trackH + U(4), textSize.Height + U(4)));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int U(int v) => Theme.Scale(this, v);
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var trackW = U(36);
        var trackH = U(20);
        var trackRect = new RectangleF(U(2), (Height - trackH) / 2f, trackW, trackH);
        var radius = trackH / 2f;

        Color trackFill;
        Color trackBorder;
        Color knobFill;

        if (!Enabled)
        {
            trackFill = Checked ? Color.FromArgb(147, 197, 253) : Theme.SurfaceHover;
            trackBorder = Theme.Border;
            knobFill = Color.White;
        }
        else if (Checked)
        {
            trackFill = _hover ? Theme.BlueHover : Theme.Blue;
            trackBorder = Color.Transparent;
            knobFill = Color.White;
        }
        else
        {
            trackFill = _hover ? Theme.SurfaceHover : Theme.SurfaceSubtle;
            trackBorder = _hover ? Theme.Muted : Theme.BorderStrong;
            knobFill = _hover ? Theme.TextSecondary : Theme.Muted;
        }

        using (var path = Theme.RoundedRect(trackRect, radius))
        {
            using (var brush = new SolidBrush(trackFill))
                g.FillPath(brush, path);
            if (trackBorder != Color.Transparent)
            {
                using var pen = new Pen(trackBorder, 1.2f);
                g.DrawPath(pen, path);
            }
            if (Focused && ShowFocusCues)
            {
                var focusRect = RectangleF.Inflate(trackRect, 1.5f, 1.5f);
                using var focusPath = Theme.RoundedRect(focusRect, focusRect.Height / 2f);
                using var focusPen = new Pen(Theme.Blue, 1.5f);
                g.DrawPath(focusPen, focusPath);
            }
        }

        var knobSize = trackH - U(6);
        var knobX = Checked ? trackRect.Right - knobSize - U(3) : trackRect.Left + U(3);
        var knobY = trackRect.Top + (trackH - knobSize) / 2f;
        using (var knobBrush = new SolidBrush(knobFill))
            g.FillEllipse(knobBrush, knobX, knobY, knobSize, knobSize);

        if (!string.IsNullOrEmpty(Text))
        {
            var textX = (int)Math.Ceiling(trackRect.Right) + U(10);
            var textColor = Enabled ? ForeColor : Theme.Muted;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(textX, 0, Math.Max(0, Width - textX), Height), textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }
}

internal sealed class SegmentedControl : Control
{
    private string[] _items = [];
    private int _selectedIndex;
    private int _hoverIndex = -1;
    private bool _darkMode;

    internal event EventHandler? SelectedIndexChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (_items.Length == 0) { _selectedIndex = 0; return; }
            var clamped = Math.Clamp(value, 0, _items.Length - 1);
            if (_selectedIndex == clamped) return;
            _selectedIndex = clamped;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool DarkMode { get => _darkMode; set { _darkMode = value; Invalidate(); } }

    internal SegmentedControl()
    {
        Font = Theme.UiFont(8.75f);
        Height = 34;
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
    }

    internal void SetItems(params string[] items)
    {
        _items = items;
        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, items.Length - 1));
        Invalidate();
    }

    private RectangleF SegmentRect(int index)
    {
        if (_items.Length == 0) return RectangleF.Empty;
        var pad = Theme.ScaleF(this, 3f);
        var usableW = Math.Max(1f, Width - pad * 2f);
        var segW = usableW / _items.Length;
        return new RectangleF(pad + index * segW, pad, segW, Math.Max(1f, Height - pad * 2f));
    }

    private int HitTest(Point point)
    {
        for (var i = 0; i < _items.Length; i++)
            if (SegmentRect(i).Contains(point)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hit = HitTest(e.Location);
        if (hit != _hoverIndex) { _hoverIndex = hit; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_hoverIndex != -1) { _hoverIndex = -1; Invalidate(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        if (e.Button == MouseButtons.Left)
        {
            var hit = HitTest(e.Location);
            if (hit >= 0) SelectedIndex = hit;
        }
        base.OnMouseDown(e);
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Left && _selectedIndex > 0) { SelectedIndex = _selectedIndex - 1; e.Handled = true; }
        else if (e.KeyCode == Keys.Right && _selectedIndex < _items.Length - 1) { SelectedIndex = _selectedIndex + 1; e.Handled = true; }
        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? (DarkMode ? Theme.Canvas : Theme.Background));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var outer = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 2f), Math.Max(1f, Height - 2f));
        var radius = Theme.ScaleF(this, 8f);
        using (var path = Theme.RoundedRect(outer, radius))
        {
            using var bg = new SolidBrush(DarkMode ? Theme.CanvasElevated : Theme.SurfaceHover);
            g.FillPath(bg, path);
            using var borderPen = new Pen(Focused ? Theme.Blue : DarkMode ? Theme.CanvasBorder : Theme.Border, Focused ? 1.4f : 1f);
            g.DrawPath(borderPen, path);
        }

        for (var i = 0; i < _items.Length; i++)
        {
            var seg = SegmentRect(i);
            var isSelected = i == _selectedIndex;
            var isHover = i == _hoverIndex;
            if (isSelected)
            {
                using var path = Theme.RoundedRect(seg, Theme.ScaleF(this, 6f));
                using var fill = new SolidBrush(DarkMode ? Theme.Blue : Theme.Surface);
                g.FillPath(fill, path);
                if (!DarkMode)
                {
                    using var border = new Pen(Theme.Border, 1f);
                    g.DrawPath(border, path);
                }
            }
            else if (isHover)
            {
                using var path = Theme.RoundedRect(seg, Theme.ScaleF(this, 6f));
                using var fill = new SolidBrush(DarkMode ? Theme.CanvasHover : Color.FromArgb(228, 234, 244));
                g.FillPath(fill, path);
            }

            var textColor = isSelected
                ? (DarkMode ? Color.White : Theme.Text)
                : (DarkMode ? Theme.CanvasMuted : Theme.TextSecondary);
            var font = isSelected ? Theme.UiFont(Font.Size, FontStyle.Bold) : Font;
            TextRenderer.DrawText(g, _items[i], font, Rectangle.Round(seg), textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }
}

internal sealed class ModernTextBox : UserControl
{
    private readonly TextBox _input = new()
    {
        BorderStyle = BorderStyle.None,
        BackColor = Theme.Surface,
        ForeColor = Theme.Text,
        Font = Theme.UiFont(9.5f)
    };
    private bool _focused;
    private bool _showPasswordToggle;
    private bool _passwordRevealed;
    private bool _toggleHover;
    private bool _useSystemPasswordChar;

    internal new event EventHandler? TextChanged;
    internal new event KeyEventHandler? KeyDown;

    internal TextBox InnerTextBox => _input;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [AllowNull]
    public override string Text { get => _input.Text; set => _input.Text = value ?? ""; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string PlaceholderText { get => _input.PlaceholderText; set => _input.PlaceholderText = value; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool UseSystemPasswordChar
    {
        get => _useSystemPasswordChar;
        set
        {
            _useSystemPasswordChar = value;
            _input.UseSystemPasswordChar = value && !_passwordRevealed;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool ShowPasswordToggle
    {
        get => _showPasswordToggle;
        set
        {
            _showPasswordToggle = value;
            LayoutInput();
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int MaxLength { get => _input.MaxLength; set => _input.MaxLength = value; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool ReadOnly { get => _input.ReadOnly; set => _input.ReadOnly = value; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string InputAccessibleName { get => _input.AccessibleName ?? ""; set => _input.AccessibleName = value; }

    internal ModernTextBox()
    {
        DoubleBuffered = true;
        Height = 38;
        BackColor = Theme.Surface;
        Controls.Add(_input);
        _input.GotFocus += (_, _) => { _focused = true; Invalidate(); };
        _input.LostFocus += (_, _) => { _focused = false; Invalidate(); };
        _input.TextChanged += (s, e) => TextChanged?.Invoke(this, e);
        _input.KeyDown += (s, e) => KeyDown?.Invoke(this, e);
        Resize += (_, _) => LayoutInput();
        LayoutInput();
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
    }

    internal void Clear()
    {
        _input.Clear();
        if (_passwordRevealed)
        {
            _passwordRevealed = false;
            _input.UseSystemPasswordChar = _useSystemPasswordChar;
            Invalidate();
        }
    }

    internal void FocusInput() => _input.Focus();

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        _input.Enabled = Enabled;
        _input.BackColor = Enabled ? Theme.Surface : Theme.SurfaceSubtle;
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        _input.Font = Font;
        LayoutInput();
    }

    private Rectangle ToggleRect()
    {
        var size = Theme.Scale(this, 26);
        return new Rectangle(Width - size - Theme.Scale(this, 6), (Height - size) / 2, size, size);
    }

    private void LayoutInput()
    {
        var padX = Theme.Scale(this, 12);
        var rightReserve = _showPasswordToggle ? Theme.Scale(this, 36) : padX;
        var inputHeight = Math.Max(16, _input.PreferredHeight);
        _input.Bounds = new Rectangle(padX, Math.Max(4, (Height - inputHeight) / 2), Math.Max(20, Width - padX - rightReserve), inputHeight);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_showPasswordToggle && Enabled)
        {
            var over = ToggleRect().Contains(e.Location);
            if (over != _toggleHover)
            {
                _toggleHover = over;
                Cursor = over ? Cursors.Hand : Cursors.IBeam;
                Invalidate();
            }
        }
        else Cursor = Cursors.IBeam;
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_toggleHover) { _toggleHover = false; Invalidate(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && _showPasswordToggle && Enabled && ToggleRect().Contains(e.Location))
        {
            _passwordRevealed = !_passwordRevealed;
            _input.UseSystemPasswordChar = _useSystemPasswordChar && !_passwordRevealed;
            Invalidate();
            _input.Focus();
            return;
        }
        _input.Focus();
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var rect = new RectangleF(1f, 1f, Math.Max(1f, Width - 3f), Math.Max(1f, Height - 3f));
        var radius = Theme.ScaleF(this, 8f);
        var fill = Enabled ? Theme.Surface : Theme.SurfaceSubtle;
        using (var path = Theme.RoundedRect(rect, radius))
        {
            using (var brush = new SolidBrush(fill))
                g.FillPath(brush, path);
            using var pen = new Pen(_focused ? Theme.Blue : Theme.BorderStrong, _focused ? 1.6f : 1f);
            g.DrawPath(pen, path);
        }

        if (_showPasswordToggle)
        {
            var toggle = ToggleRect();
            if (_toggleHover)
            {
                using var hoverPath = Theme.RoundedRect(toggle, Theme.ScaleF(this, 6f));
                using var hoverBrush = new SolidBrush(Theme.SurfaceHover);
                g.FillPath(hoverBrush, hoverPath);
            }
            DrawEyeGlyph(g, toggle, _passwordRevealed, Enabled ? Theme.TextSecondary : Theme.Muted);
        }
    }

    private void DrawEyeGlyph(Graphics g, Rectangle area, bool open, Color color)
    {
        var s = Theme.ScaleF(this, 1f);
        var cx = area.X + area.Width / 2f;
        var cy = area.Y + area.Height / 2f;
        using var pen = new Pen(color, 1.5f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(color);
        var w = 14f * s;
        var h = 8.5f * s;
        g.DrawArc(pen, cx - w / 2f, cy - h / 2f, w, h, 200, 140);
        g.DrawArc(pen, cx - w / 2f, cy - h / 2f, w, h, 20, 140);
        var pupil = 4.2f * s;
        g.FillEllipse(brush, cx - pupil / 2f, cy - pupil / 2f, pupil, pupil);
        if (!open)
            g.DrawLine(pen, cx - 5.8f * s, cy + 4.8f * s, cx + 5.8f * s, cy - 4.8f * s);
    }
}

internal sealed class StepProgressView : Control
{
    private static readonly string[] Steps = ["连接会话", "启动组件", "准备画面", "输入就绪"];
    private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 33 };
    private int _activeStep = -1;
    private float _phase;

    internal StepProgressView()
    {
        Size = new Size(440, 68);
        BackColor = Theme.Canvas;
        Visible = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _animTimer.Tick += (_, _) =>
        {
            _phase = (_phase + 0.032f) % 1f;
            Invalidate();
        };
    }

    internal void SetProgress(int activeStepIndex, bool animated)
    {
        _activeStep = activeStepIndex;
        bool shouldShow = activeStepIndex >= 0;
        if (Visible != shouldShow) Visible = shouldShow;
        if (shouldShow && animated)
        {
            if (!_animTimer.Enabled) _animTimer.Start();
        }
        else if (_animTimer.Enabled)
        {
            _animTimer.Stop();
        }
        Invalidate();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible && _animTimer.Enabled) _animTimer.Stop();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_activeStep < 0) return;
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int U(int v) => Theme.Scale(this, v);
        var marginX = U(36);
        var trackY = U(14);
        var stepCount = Steps.Length;
        var usableW = Math.Max(1, Width - marginX * 2);
        var stepSpan = usableW / (float)(stepCount - 1);

        // Background track line
        using (var basePen = new Pen(Theme.CanvasBorder, U(2)))
            g.DrawLine(basePen, marginX, trackY, Width - marginX, trackY);

        // Completed track line
        if (_activeStep > 0)
        {
            var doneEnd = marginX + Math.Min(_activeStep, stepCount - 1) * stepSpan;
            using var donePen = new Pen(Theme.Blue, U(2));
            g.DrawLine(donePen, marginX, trackY, doneEnd, trackY);
        }

        // Step nodes and labels
        var captionFont = Theme.UiFont(8.25f);
        var activeFont = Theme.UiFont(8.25f, FontStyle.Bold);
        var dotR = U(5);
        for (var i = 0; i < stepCount; i++)
        {
            var cx = marginX + i * stepSpan;
            var completed = i < _activeStep;
            var current = i == _activeStep;

            if (current)
            {
                var pulse = (float)(0.5 + 0.5 * Math.Sin(_phase * Math.PI * 2));
                var ringR = dotR + U(2) + pulse * U(3);
                using var ringBrush = new SolidBrush(Color.FromArgb((int)(90 - pulse * 55), 59, 130, 246));
                g.FillEllipse(ringBrush, cx - ringR, trackY - ringR, ringR * 2, ringR * 2);
            }

            var nodeColor = completed ? Theme.Green : current ? Theme.Blue : Theme.CanvasBorder;
            using (var nodeBrush = new SolidBrush(nodeColor))
                g.FillEllipse(nodeBrush, cx - dotR, trackY - dotR, dotR * 2, dotR * 2);

            if (completed)
            {
                using var checkPen = new Pen(Color.White, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLines(checkPen, [new PointF(cx - 2.6f, trackY), new PointF(cx - 0.6f, trackY + 2.2f), new PointF(cx + 2.8f, trackY - 2.2f)]);
            }
            else if (current)
            {
                using var innerBrush = new SolidBrush(Color.White);
                g.FillEllipse(innerBrush, cx - 2f, trackY - 2f, 4f, 4f);
            }

            var labelColor = completed ? Theme.CanvasText : current ? Color.FromArgb(147, 197, 253) : Theme.CanvasMuted;
            var labelRect = new Rectangle((int)(cx - stepSpan / 2f), trackY + U(10), (int)stepSpan, U(22));
            TextRenderer.DrawText(g, Steps[i], current ? activeFont : captionFont, labelRect, labelColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        // Indeterminate shimmer bar beneath labels
        var barY = Height - U(7);
        var barRect = new RectangleF(marginX, barY, usableW, U(3));
        using (var barPath = Theme.RoundedRect(barRect, U(2)))
        {
            using var barBg = new SolidBrush(Theme.CanvasElevated);
            g.FillPath(barBg, barPath);
            var segW = usableW * 0.28f;
            var segX = marginX - segW + (usableW + segW) * _phase;
            var state = g.Save();
            g.SetClip(barPath);
            using var segBrush = new LinearGradientBrush(
                new PointF(segX, barY), new PointF(segX + segW, barY),
                Color.FromArgb(0, 59, 130, 246), Color.FromArgb(240, 96, 165, 250));
            segBrush.SetBlendTriangularShape(0.5f);
            g.FillRectangle(segBrush, segX, barY, segW, U(3));
            g.Restore(state);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _animTimer.Dispose();
        base.Dispose(disposing);
    }
}

internal enum ToastKind { Info, Success, Warning }

internal sealed class ToastBanner : Control
{
    private readonly System.Windows.Forms.Timer _hideTimer = new();
    private ToastKind _kind = ToastKind.Info;

    internal ToastBanner()
    {
        Font = Theme.UiFont(8.75f, FontStyle.Bold);
        Visible = false;
        Height = 34;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Visible = false;
        };
    }

    internal void ShowMessage(string text, ToastKind kind = ToastKind.Info, int durationMs = 2600)
    {
        _kind = kind;
        Text = text;
        var textWidth = TextRenderer.MeasureText(text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        Size = new Size(Math.Clamp(textWidth + Theme.Scale(this, 48), Theme.Scale(this, 140), Theme.Scale(this, 460)), Theme.Scale(this, 34));
        Visible = true;
        BringToFront();
        _hideTimer.Stop();
        _hideTimer.Interval = Math.Max(800, durationMs);
        _hideTimer.Start();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var (fill, border, fg, accent) = _kind switch
        {
            ToastKind.Success => (Theme.GreenSoft, Theme.GreenBorder, Color.FromArgb(6, 95, 70), Theme.Green),
            ToastKind.Warning => (Theme.AmberSoft, Theme.AmberBorder, Color.FromArgb(146, 64, 14), Theme.Amber),
            _ => (Theme.BlueSoft, Theme.BlueBorder, Color.FromArgb(30, 64, 175), Theme.Blue)
        };

        var rect = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 2f), Math.Max(1f, Height - 2f));
        using (var path = Theme.RoundedRect(rect, rect.Height / 2f))
        {
            using var bg = new SolidBrush(fill);
            g.FillPath(bg, path);
            using var pen = new Pen(border, 1.2f);
            g.DrawPath(pen, path);
        }

        int U(int v) => Theme.Scale(this, v);
        var dotSize = U(8);
        using (var dotBrush = new SolidBrush(accent))
            g.FillEllipse(dotBrush, U(14), (Height - dotSize) / 2f, dotSize, dotSize);

        var textX = U(28);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(textX, 0, Math.Max(0, Width - textX - U(14)), Height), fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hideTimer.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class ModernMenuRenderer : ToolStripProfessionalRenderer
{
    internal ModernMenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(Theme.Surface);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(Theme.BorderStrong, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(4, 2, e.Item.Width - 8, e.Item.Height - 4);
        using var path = Theme.RoundedRect(rect, 5f);
        using var brush = new SolidBrush(Theme.BlueSoft);
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2;
        using var pen = new Pen(Theme.Border, 1f);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    private sealed class MenuColors : ProfessionalColorTable
    {
        public override Color MenuBorder => Theme.BorderStrong;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => Theme.BlueSoft;
        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
    }
}

internal sealed class ConfirmDialog : Form
{
    private ConfirmDialog(string title, string message, string confirmText, string cancelText, bool destructive)
    {
        SuspendLayout();
        Theme.Style(this, title, new Size(440, 210), Theme.Surface);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Surface;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(22, 20, 22, 18),
            BackColor = Theme.Surface
        };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            Margin = Padding.Empty
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 46));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var badge = new Panel { Size = new Size(34, 34), Margin = new Padding(0, 2, 12, 0), BackColor = Theme.Surface };
        badge.Paint += (_, pe) =>
        {
            pe.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var fill = destructive ? Theme.RedSoft : Theme.AmberSoft;
            var fg = destructive ? Theme.Red : Theme.Amber;
            using var bgBrush = new SolidBrush(fill);
            pe.Graphics.FillEllipse(bgBrush, 1, 1, badge.Width - 3, badge.Height - 3);
            using var pen = new Pen(fg, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            var cx = badge.Width / 2f;
            pe.Graphics.DrawLine(pen, cx, badge.Height * 0.28f, cx, badge.Height * 0.56f);
            using var dotBrush = new SolidBrush(fg);
            pe.Graphics.FillEllipse(dotBrush, cx - 1.5f, badge.Height * 0.67f, 3f, 3f);
        };

        var heading = Theme.Label(title, 10.5f, Theme.Text, FontStyle.Bold);
        heading.Margin = new Padding(0, 2, 0, 6);

        var text = Theme.Label(message, 9f, Theme.TextSecondary);
        text.MaximumSize = new Size(340, 0);
        text.Margin = Padding.Empty;

        body.Controls.Add(badge, 0, 0);
        body.SetRowSpan(badge, 2);
        body.Controls.Add(heading, 1, 0);
        body.Controls.Add(text, 1, 1);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 8, 0, 0),
            Margin = Padding.Empty
        };

        var confirm = new ActionButton(AppIcon.None, confirmText, (_, _) => { DialogResult = DialogResult.OK; Close(); }, primary: true)
        {
            Destructive = destructive,
            AutoSize = true,
            Margin = Padding.Empty
        };
        var cancel = new ActionButton(AppIcon.None, cancelText, (_, _) => { DialogResult = DialogResult.Cancel; Close(); })
        {
            AutoSize = true,
            Margin = new Padding(0, 0, 8, 0)
        };
        footer.Controls.Add(confirm);
        footer.Controls.Add(cancel);

        root.Controls.Add(body, 0, 0);
        root.Controls.Add(footer, 0, 1);
        Controls.Add(root);

        CancelButton = cancel;
        AcceptButton = destructive ? cancel : confirm;
        var textMeasured = TextRenderer.MeasureText(message, text.Font, new Size(340, 0), TextFormatFlags.WordBreak);
        ClientSize = new Size(440, Math.Clamp(textMeasured.Height + 132, 180, 420));
        ResumeLayout(true);
    }

    internal static bool Show(IWin32Window? owner, string title, string message, string confirmText = "继续", string cancelText = "取消", bool destructive = false)
    {
        using var dialog = new ConfirmDialog(title, message, confirmText, cancelText, destructive);
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }
}
