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
    internal event Action? CollapseRequested;

    private bool compact;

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

    private readonly Button modeButton = new() { FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei UI", 7.5f), Size = new Size(44, 20), BackColor = Theme.Surface, Cursor = Cursors.Hand, TabStop = false };
    private readonly Button collapseButton = new() { FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei UI", 7.5f), Size = new Size(24, 20), Text = "«", BackColor = Theme.Surface, Cursor = Cursors.Hand, TabStop = false };

    private void UpdateModeButton() => modeButton.Invalidate();

    private void DrawModeGlyph(Graphics graphics, Rectangle area)
    {
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var pen = new Pen(Theme.Muted, 1.4f);
        var cx = area.Width / 2; var cy = area.Height / 2;
        if (compact)
        {
            // currently compact, glyph shows the preview mode it switches to: framed thumbnail + lines
            graphics.DrawRectangle(pen, cx - 9, cy - 5, 8, 6);
            graphics.DrawLine(pen, cx + 2, cy - 3, cx + 9, cy - 3);
            graphics.DrawLine(pen, cx + 2, cy + 1, cx + 9, cy + 1);
        }
        else
        {
            // currently preview, glyph shows compact list rows
            graphics.DrawLine(pen, cx - 8, cy - 4, cx + 8, cy - 4);
            graphics.DrawLine(pen, cx - 8, cy, cx + 8, cy);
            graphics.DrawLine(pen, cx - 8, cy + 4, cx + 8, cy + 4);
        }
    }

    /// <summary>Session-scoped action invoked from a card: "start" or "stop" for the given agent id.</summary>
    internal event Action<string, string>? ActionRequested;

    internal AgentSidebar()
    {
        DoubleBuffered = true;
        modeButton.Click += (_, _) => ModeToggleRequested?.Invoke();
        collapseButton.Click += (_, _) => CollapseRequested?.Invoke();
        modeButton.Text = "";
        collapseButton.Text = "";
        modeButton.Paint += (_, pe) => DrawModeGlyph(pe.Graphics, modeButton.ClientRectangle);
        collapseButton.Paint += (_, pe) =>
        {
            pe.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(Theme.Muted);
            var cx = collapseButton.Width / 2; var cy = collapseButton.Height / 2;
            pe.Graphics.FillPolygon(brush, new[] { new Point(cx + 3, cy - 5), new Point(cx + 3, cy + 5), new Point(cx - 3, cy) });
        };
        modeButton.FlatAppearance.BorderColor = Theme.Border;
        collapseButton.FlatAppearance.BorderColor = Theme.Border;
        UpdateModeButton();
        Controls.Add(modeButton);
        Controls.Add(collapseButton);
        LayoutHeaderButtons();
        Resize += (_, _) => LayoutHeaderButtons();
        BackColor = Theme.Surface;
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

    private Rectangle ActionBounds(Rectangle card)
        => new(card.Right - 66, card.Bottom - 32, 56, 24);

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
            if (action is not null && ActionBounds(CardBounds(i)).Contains(e.Location))
            {
                ActionRequested?.Invoke(entries[i].AgentId, action);
                return;
            }
            SelectionChanged?.Invoke(entries[i].AgentId);
            return;
        }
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
        collapseButton.Location = new Point(Math.Max(0, ClientSize.Width - collapseButton.Width - 8), 6);
        modeButton.Location = new Point(Math.Max(0, collapseButton.Left - modeButton.Width - 4), 6);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var titleFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        using var smallFont = new Font("Microsoft YaHei UI", 8f);
        using var idFont = new Font("Consolas", 8.5f);
        var top = CardPadding - 2 + AutoScrollPosition.Y;
        using (var headerBrush = new SolidBrush(Theme.Muted))
            graphics.DrawString(serviceReachable ? "桌面现场" : "服务不可达", titleFont, headerBrush, CardPadding, top);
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
                var badgeC = PhaseBadge(entry.Phase);
                using (var dotBrush = new SolidBrush(badgeC.Color))
                    graphics.FillEllipse(dotBrush, bounds.X + 8, bounds.Y + 9, 8, 8);
                var shortC = entry.AgentId.StartsWith("backdesk-", StringComparison.Ordinal) ? entry.AgentId["backdesk-".Length..] : entry.AgentId;
                using (var brush = new SolidBrush(Theme.Text))
                    graphics.DrawString(shortC, idFont, brush, bounds.X + 22, bounds.Y + 5);
                using (var brush = new SolidBrush(entry.Phase == 11 ? Theme.Red : Theme.Muted))
                    graphics.DrawString(badgeC.Text + (entry.SessionId is uint cid ? " · 会话 " + cid : ""), smallFont, brush, bounds.X + 22, bounds.Y + 20);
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
            else
            {
                var badge = PhaseBadge(entry.Phase);
                using var brush = new SolidBrush(Color.FromArgb(148, 163, 184));
                var text = entry.Phase == 6 ? "捕获中…" : badge.Text;
                var size = graphics.MeasureString(text, smallFont);
                graphics.DrawString(text, smallFont, brush,
                    thumbArea.X + (thumbArea.Width - size.Width) / 2, thumbArea.Y + (thumbArea.Height - size.Height) / 2);
            }
            using (var borderPen = new Pen(Theme.Border, 1f))
                graphics.DrawRectangle(borderPen, thumbArea);
            var textTop = thumbArea.Bottom + 5;
            var short_id = entry.AgentId.StartsWith("backdesk-", StringComparison.Ordinal) ? entry.AgentId["backdesk-".Length..] : entry.AgentId;
            using (var brush = new SolidBrush(Theme.Text))
                graphics.DrawString(short_id, idFont, brush, bounds.X + 8, textTop);
            var badge2 = PhaseBadge(entry.Phase);
            using (var dotBrush = new SolidBrush(badge2.Color))
                graphics.FillEllipse(dotBrush, bounds.X + 8, textTop + 26, 8, 8);
            using (var brush = new SolidBrush(entry.Phase == 11 ? Theme.Red : Theme.Muted))
                graphics.DrawString(badge2.Text + (entry.SessionId is uint id ? " · 会话 " + id : ""), smallFont, brush, bounds.X + 22, textTop + 21);
            if (!string.IsNullOrEmpty(entry.InstanceName))
                using (var brush = new SolidBrush(Theme.Muted))
                    graphics.DrawString(entry.InstanceName, smallFont, brush, bounds.X + 8, textTop + 41);
            var action = ActionFor(entry.Phase);
            if (action is not null)
            {
                var actionBounds = ActionBounds(bounds);
                var stopping = entry.Phase is 2 or 3 or 5;
                var destructive = action == "stop";
                var fillColor = destructive ? Color.FromArgb(254, 242, 242) : Color.FromArgb(239, 246, 255);
                var edgeColor = destructive ? Theme.Red : Theme.Blue;
                using (var fillBrush = new SolidBrush(fillColor))
                using (var edgePen = new Pen(edgeColor, 1f))
                {
                    graphics.FillRectangle(fillBrush, actionBounds);
                    graphics.DrawRectangle(edgePen, actionBounds);
                }
                var label = action == "start" ? "启动" : "结束";
                using var actionBrush = new SolidBrush(edgeColor);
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
