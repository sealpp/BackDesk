using BackDesk.Runtime;

namespace BackDesk.UI;

/// <summary>
/// Owner-drawn agent list for core mode: one card per service-side agent with a
/// live thumbnail, phase badge, and instance information. Cards follow the
/// monitor as the source of truth; selection drives the main viewport.
/// </summary>
internal sealed class AgentSidebar : Panel
{
    private const int CardPadding = 10;
    private const int CardGap = 8;
    private const int HeaderHeight = 26;

    private readonly Dictionary<string, Image> images = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> imageSources = new(StringComparer.Ordinal);
    private CoreAgentMonitor.Entry[] entries = [];
    private string? hovered;
    private string? selected;
    private bool serviceReachable = true;

    internal event Action<string?>? SelectionChanged;

    /// <summary>Raised when the header mode toggle is clicked.</summary>
    internal event Action? ModeToggleRequested;

    /// <summary>Raised when the header collapse button is clicked.</summary>
    internal event Action? PinToggleRequested;

    private bool compact;
    private bool pinned = true;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Pinned
    {
        get => pinned;
        set
        {
            if (pinned == value) return;
            pinned = value;
            pinButton.Invalidate();
        }
    }

    /// <summary>Compact mode renders single-line rows without thumbnails for fast switching.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Compact
    {
        get => compact;
        set
        {
            if (compact == value) return;
            compact = value;
            UpdateModeButton();
            Invalidate();
        }
    }

    private readonly Button modeButton = new() { FlatStyle = FlatStyle.Flat, Size = new Size(22, 22), BackColor = Color.FromArgb(241, 245, 249), Cursor = Cursors.Hand, TabStop = false };
    private readonly Button pinButton = new() { FlatStyle = FlatStyle.Flat, Size = new Size(22, 22), BackColor = Color.FromArgb(241, 245, 249), Cursor = Cursors.Hand, TabStop = false };

    private void UpdateModeButton() => modeButton.Invalidate();

    private void DrawModeGlyph(Graphics graphics, Rectangle area)
    {
        // Conventional view-toggle iconography: bulleted list rows for compact,
        // a 2x2 thumbnail grid for preview - the glyph shows the mode it switches TO.
        // Everything is computed from the center so the icon sits centered in the button.
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var pen = new Pen(Theme.Muted, 1.3f);
        using var brush = new SolidBrush(Theme.Muted);
        var cx = area.Width / 2; var cy = area.Height / 2;
        if (compact)
        {
            for (var gx = 0; gx < 2; gx++)
                for (var gy = 0; gy < 2; gy++)
                    graphics.DrawRectangle(pen, cx - 6 + gx * 7, cy - 6 + gy * 7, 5, 5);
        }
        else
        {
            for (var row = 0; row < 3; row++)
            {
                var y = cy - 5 + row * 5;
                graphics.FillRectangle(brush, cx - 6, y, 2, 2);
                graphics.DrawLine(pen, cx - 2, y + 1, cx + 6, y + 1);
            }
        }
    }

    private void DrawPinGlyph(Graphics graphics, Rectangle area)
    {
        // Visual Studio style auto-hide pin, tilted 45 degrees: filled when pinned,
        // outline when floating.
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var pen = new Pen(Theme.Muted, 1.3f);
        using var brush = new SolidBrush(Theme.Muted);
        graphics.TranslateTransform(area.Width / 2f, area.Height / 2f);
        graphics.RotateTransform(45);
        var head = new RectangleF(-3f, -6f, 6f, 4.5f);
        if (pinned)
        {
            graphics.FillEllipse(brush, head);
            graphics.FillPolygon(brush, new[] { new PointF(-1.6f, -2f), new PointF(1.6f, -2f), new PointF(0f, 6f) });
        }
        else
        {
            graphics.DrawEllipse(pen, head);
            graphics.DrawLine(pen, 0, -1.5f, 0, 6f);
        }
        graphics.ResetTransform();
    }

    /// <summary>Session-scoped action invoked from a card: "start" or "stop" for the given agent id.</summary>
    internal event Action<string, string>? ActionRequested;

    internal AgentSidebar()
    {
        DoubleBuffered = true;
        modeButton.Click += (_, _) => ModeToggleRequested?.Invoke();
        pinButton.Click += (_, _) => PinToggleRequested?.Invoke();
        modeButton.Text = "";
        pinButton.Text = "";
        modeButton.Paint += (_, pe) => DrawModeGlyph(pe.Graphics, modeButton.ClientRectangle);
        pinButton.Paint += (_, pe) => DrawPinGlyph(pe.Graphics, pinButton.ClientRectangle);
        modeButton.FlatAppearance.BorderColor = Theme.Border;
        pinButton.FlatAppearance.BorderColor = Theme.Border;
        UpdateModeButton();
        Controls.Add(modeButton);
        Controls.Add(pinButton);
        LayoutHeaderButtons();
        Resize += (_, _) => LayoutHeaderButtons();
        BackColor = Color.FromArgb(241, 245, 249);
        Width = 228;
        Dock = DockStyle.Fill;
        Cursor = Cursors.Hand;
        AutoScroll = true;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal string? SelectedAgentId
    {
        get => selected;
        set
        {
            if (string.Equals(selected, value, StringComparison.Ordinal)) return;
            selected = value;
            Invalidate();
        }
    }

    internal void UpdateEntries(CoreAgentMonitor.Entry[] value, bool reachable)
    {
        entries = value;
        serviceReachable = reachable;
        AutoScrollMinSize = new Size(0, CardPadding + HeaderHeight + value.Length * (CardHeight() + CardGap) + CardPadding);
        if (selected is not null && value.All(entry => entry.AgentId != selected))
            SelectionChanged?.Invoke(null);
        var live = new HashSet<string>(value.Select(entry => entry.AgentId), StringComparer.Ordinal);
        foreach (var id in images.Keys.Where(id => !live.Contains(id)).ToArray())
        {
            images[id].Dispose();
            images.Remove(id);
            imageSources.Remove(id);
        }
        Invalidate();
    }

    private Image? ThumbnailFor(CoreAgentMonitor.Entry entry)
    {
        if (entry.Thumbnail is null) return null;
        if (imageSources.TryGetValue(entry.AgentId, out var source) && ReferenceEquals(source, entry.Thumbnail))
            return images.GetValueOrDefault(entry.AgentId);
        try
        {
            using var memory = new MemoryStream(entry.Thumbnail, writable: false);
            var decoded = Image.FromStream(memory);
            if (images.Remove(entry.AgentId, out var previous)) previous.Dispose();
            images[entry.AgentId] = decoded;
            imageSources[entry.AgentId] = entry.Thumbnail;
            return decoded;
        }
        catch (Exception error) when (error is ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    private int CardHeight()
    {
        if (compact) return 38;
        var width = ClientSize.Width - CardPadding * 2;
        var thumb = (int)((width - 16) * 9 / 16.0);
        // top padding + thumbnail + gap + id row + badge row + instance row + bottom padding
        return 8 + thumb + 5 + 20 + 20 + 20 + 8;
    }

    private Rectangle CardBounds(int index)
    {
        var width = ClientSize.Width - CardPadding * 2;
        var height = CardHeight();
        return new Rectangle(CardPadding, CardPadding + HeaderHeight + index * (height + CardGap) + AutoScrollPosition.Y, width, height);
    }

    private string? HitTest(Point point)
    {
        for (var i = 0; i < entries.Length; i++)
            if (CardBounds(i).Contains(point)) return entries[i].AgentId;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = HitTest(e.Location);
        if (hit == hovered) return;
        hovered = hit;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hovered = null;
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Invalidate();
    }

    private Rectangle ActionBounds(Rectangle bounds)
    {
        // Centered over the thumbnail zone; visible only while the card is hovered.
        var thumbH = (int)((bounds.Width - 16) * 9 / 16.0);
        return new Rectangle(bounds.X + bounds.Width / 2 - 34, bounds.Y + 8 + thumbH / 2 - 13, 68, 26);
    }

    private static Rectangle CompactActionBounds(Rectangle bounds)
    {
        return new Rectangle(bounds.Right - 64, bounds.Y + bounds.Height / 2 - 11, 56, 22);
    }

    private static string? ActionFor(int phase) => phase switch
    {
        -1 => "start",
        6 or 2 or 3 or 5 => "stop",
        _ => null
    };

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        for (var i = 0; i < entries.Length; i++)
        {
            if (!CardBounds(i).Contains(e.Location)) continue;
            var action = ActionFor(entries[i].Phase);
            var zone = compact ? CompactActionBounds(CardBounds(i)) : ActionBounds(CardBounds(i));
            if (action is not null && string.Equals(hovered, entries[i].AgentId, StringComparison.Ordinal) && zone.Contains(e.Location))
            {
                ActionRequested?.Invoke(entries[i].AgentId, action);
                return;
            }
            SelectionChanged?.Invoke(entries[i].AgentId);
            return;
        }
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        var d = radius * 2;
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static (string Text, Color Color) PhaseBadge(int phase) => phase switch
    {
        -1 => ("未启动", Theme.Muted),
        6 => ("运行中", Theme.Green),
        2 or 3 or 5 => ("启动中", Theme.Blue),
        10 => ("停止中", Theme.Muted),
        11 => ("故障", Theme.Red),
        _ => ("未知", Theme.Muted)
    };

    private void LayoutHeaderButtons()
    {
        // Uniform 22x22 targets, 6px gap, 8px right inset, centered in the header row.
        pinButton.Location = new Point(Math.Max(0, ClientSize.Width - 22 - 8), 5);
        modeButton.Location = new Point(Math.Max(0, pinButton.Left - 22 - 6), 5);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var dividerPen = new Pen(Theme.Border, 1f))
            graphics.DrawLine(dividerPen, ClientSize.Width - 1, 0, ClientSize.Width - 1, ClientSize.Height);
        using var titleFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        using var smallFont = new Font("Microsoft YaHei UI", 8f);
        using var idFont = new Font("Consolas", 8.5f);
        var top = CardPadding - 2 + AutoScrollPosition.Y;
        if (!serviceReachable)
        {
            using var brush = new SolidBrush(Theme.Red);
            graphics.DrawString("SessionCore 服务未响应", smallFont, brush, CardPadding, top + 22);
            return;
        }
        if (entries.Length == 0)
        {
            using var brush = new SolidBrush(Theme.Muted);
            var hint = "暂无桌面现场\n\nAI 客户端通过 MCP\n启动桌面后会自动\n出现在这里。";
            graphics.DrawString(hint, smallFont, brush, new RectangleF(CardPadding, top + HeaderHeight + 8, ClientSize.Width - CardPadding * 2, 130));
            return;
        }
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var bounds = CardBounds(i);
            var isSelected = string.Equals(entry.AgentId, selected, StringComparison.Ordinal);
            var isHovered = string.Equals(entry.AgentId, hovered, StringComparison.Ordinal);
            var fill = isSelected ? Color.FromArgb(235, 242, 255) : isHovered ? Color.FromArgb(245, 248, 252) : Theme.Surface;
            using (var cardBrush = new SolidBrush(fill))
            using (var borderPen = new Pen(isSelected ? Theme.Blue : Theme.Border, isSelected ? 1.6f : 1f))
            {
                graphics.FillRectangle(cardBrush, bounds);
                graphics.DrawRectangle(borderPen, bounds);
            }
            if (compact)
            {
                // One line: state dot + name on the left; hover reveals the session action
                // at the row's right end. The dot alone carries the phase - no status text.
                var badgeC = PhaseBadge(entry.Phase);
                using (var dotBrush = new SolidBrush(badgeC.Color))
                    graphics.FillEllipse(dotBrush, bounds.X + 8, bounds.Y + bounds.Height / 2 - 4, 8, 8);
                var shortC = entry.AgentId.StartsWith("backdesk-", StringComparison.Ordinal) ? entry.AgentId["backdesk-".Length..] : entry.AgentId;
                using (var brush = new SolidBrush(Theme.Text))
                    graphics.DrawString(shortC, idFont, brush, bounds.X + 22, bounds.Y + bounds.Height / 2 - 7);
                var actionC = ActionFor(entry.Phase);
                if (actionC is not null && isHovered)
                {
                    var zoneR = CompactActionBounds(bounds);
                    var destructiveC = actionC == "stop";
                    var edgeC = destructiveC ? Theme.Red : Theme.Blue;
                    using (var fillBrush = new SolidBrush(destructiveC ? Color.FromArgb(254, 242, 242) : Color.FromArgb(239, 246, 255)))
                    using (var edgePen = new Pen(edgeC, 1f))
                    using (var pathC = RoundedRect(zoneR, 4))
                    {
                        graphics.FillPath(fillBrush, pathC);
                        graphics.DrawPath(edgePen, pathC);
                    }
                    var labelC = actionC == "start" ? "启动" : "结束";
                    using var brushC = new SolidBrush(edgeC);
                    var sizeC = graphics.MeasureString(labelC, smallFont);
                    graphics.DrawString(labelC, smallFont, brushC,
                        zoneR.X + (zoneR.Width - sizeC.Width) / 2,
                        zoneR.Y + (zoneR.Height - sizeC.Height) / 2 - 1);
                }
                continue;
            }
            var thumbArea = new Rectangle(bounds.X + 8, bounds.Y + 8, bounds.Width - 16, (int)((bounds.Width - 16) * 9 / 16.0));
            var image = entry.Phase == 6 ? ThumbnailFor(entry) : null;
            using (var thumbBrush = new SolidBrush(Theme.Canvas))
                graphics.FillRectangle(thumbBrush, thumbArea);
            if (image is not null)
            {
                var fit = DesktopHost.FitDesktop(thumbArea.Size, image.Size, true);
                fit.Offset(thumbArea.Location);
                graphics.DrawImage(image, fit);
            }
            using (var borderPen = new Pen(Theme.Border, 1f))
                graphics.DrawRectangle(borderPen, thumbArea);
            var textTop = thumbArea.Bottom + 5;
            var short_id = entry.AgentId.StartsWith("backdesk-", StringComparison.Ordinal) ? entry.AgentId["backdesk-".Length..] : entry.AgentId;
            // State dot sits inline before the name; color alone carries the phase, no
            // status words. Secondary line shows only identifiers: session and instance.
            var badge2 = PhaseBadge(entry.Phase);
            using (var dotBrush = new SolidBrush(badge2.Color))
                graphics.FillEllipse(dotBrush, bounds.X + 8, textTop + 4, 8, 8);
            using (var brush = new SolidBrush(Theme.Text))
                graphics.DrawString(short_id, idFont, brush, bounds.X + 22, textTop);
            var info = (entry.SessionId is uint sid ? "会话 " + sid : "") + (entry.SessionId is uint && !string.IsNullOrEmpty(entry.InstanceName) ? " · " : "") + (entry.InstanceName ?? "");
            if (entry.SessionId is null && string.IsNullOrEmpty(entry.InstanceName)) info = "";
            if (info.Length > 0)
                using (var brush = new SolidBrush(entry.Phase == 11 ? Theme.Red : Theme.Muted))
                    graphics.DrawString(info, smallFont, brush, bounds.X + 22, textTop + 20);
            var action = ActionFor(entry.Phase);
            if (action is not null && isHovered)
            {
                var actionBounds = ActionBounds(bounds);
                var destructive = action == "stop";
                using (var fillBrush = new SolidBrush(destructive ? Color.FromArgb(225, 220, 38, 38) : Color.FromArgb(225, 37, 99, 235)))
                using (var edgePen = new Pen(Color.White, 1f))
                using (var path = RoundedRect(actionBounds, 5))
                {
                    graphics.FillPath(fillBrush, path);
                    graphics.DrawPath(edgePen, path);
                }
                var label = action == "start" ? "启动" : "结束";
                using var actionBrush = new SolidBrush(Color.White);
                var labelSize = graphics.MeasureString(label, smallFont);
                graphics.DrawString(label, smallFont, actionBrush,
                    actionBounds.X + (actionBounds.Width - labelSize.Width) / 2,
                    actionBounds.Y + (actionBounds.Height - labelSize.Height) / 2 - 1);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var image in images.Values) image.Dispose();
            images.Clear();
            imageSources.Clear();
        }
        base.Dispose(disposing);
    }
}
