using System.ComponentModel;
using System.Drawing.Drawing2D;
using BackDesk.Runtime;

namespace BackDesk.UI;

/// <summary>
/// Owner-drawn agent list for core mode: one card per service-side agent with a
/// live thumbnail, phase badge, and instance information. Cards follow the
/// monitor as the source of truth; selection drives the main viewport.
/// </summary>
internal sealed class AgentSidebar : Panel
{
    private const int BaseCardPadding = 10;
    private const int BaseCardGap = 8;
    private const int BaseHeaderHeight = 40;

    private readonly Dictionary<string, Image> images = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> imageSources = new(StringComparer.Ordinal);
    private readonly ToolTip tips = new() { InitialDelay = 300, AutoPopDelay = 4000 };
    private readonly ContextMenuStrip cardMenu = new() { Renderer = new ModernMenuRenderer(), Font = Theme.UiFont(9f) };
    private CoreAgentMonitor.Entry[] entries = [];
    private string? hovered;
    private bool hoveredAction;
    private string? selected;
    private bool serviceReachable = true;
    private bool modeHover;
    private bool pinHover;

    internal event Action<string?>? SelectionChanged;

    /// <summary>Raised when the header mode toggle is clicked.</summary>
    internal event Action? ModeToggleRequested;

    /// <summary>Raised when the header collapse button is clicked.</summary>
    internal event Action? PinToggleRequested;

    /// <summary>Session-scoped action invoked from a card: "start" or "stop" for the given agent id.</summary>
    internal event Action<string, string>? ActionRequested;

    /// <summary>Raised to show a transient user notice (e.g., Agent ID copied).</summary>
    internal event Action<string>? NoticeRequested;

    private bool compact;
    private bool pinned = true;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Pinned
    {
        get => pinned;
        set
        {
            if (pinned == value) return;
            pinned = value;
            UpdateHeaderTooltips();
            pinButton.Invalidate();
        }
    }

    /// <summary>Compact mode renders single-line rows without thumbnails for fast switching.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Compact
    {
        get => compact;
        set
        {
            if (compact == value) return;
            compact = value;
            UpdateHeaderTooltips();
            UpdateScrollSize();
            modeButton.Invalidate();
            Invalidate();
        }
    }

    private readonly Button modeButton = new()
    {
        FlatStyle = FlatStyle.Flat,
        Size = new Size(26, 26),
        BackColor = Theme.Background,
        Cursor = Cursors.Hand,
        TabStop = false,
        Text = ""
    };
    private readonly Button pinButton = new()
    {
        FlatStyle = FlatStyle.Flat,
        Size = new Size(26, 26),
        BackColor = Theme.Background,
        Cursor = Cursors.Hand,
        TabStop = false,
        Text = ""
    };

    private int U(int px) => Theme.Scale(this, px);
    private int HeaderHeightPx => U(BaseHeaderHeight);
    private int CardPaddingPx => U(BaseCardPadding);
    private int CardGapPx => U(BaseCardGap);

    private void UpdateHeaderTooltips()
    {
        modeButton.AccessibleName = compact ? "切换到卡片预览" : "切换到紧凑列表";
        pinButton.AccessibleName = pinned ? "取消固定（悬停自动展开）" : "固定侧边栏";
        tips.SetToolTip(modeButton, modeButton.AccessibleName);
        tips.SetToolTip(pinButton, pinButton.AccessibleName);
    }

    private void DrawHeaderButtonChrome(Graphics g, Rectangle area, bool hover, bool active)
    {
        g.Clear(Theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (!hover && !active) return;
        var rect = new RectangleF(1, 1, area.Width - 3, area.Height - 3);
        using var path = Theme.RoundedRect(rect, Theme.ScaleF(this, 6f));
        using var bg = new SolidBrush(active ? Theme.BlueSoft : Theme.SurfaceHover);
        g.FillPath(bg, path);
        if (active)
        {
            using var border = new Pen(Theme.BlueBorder, 1f);
            g.DrawPath(border, path);
        }
    }

    private void DrawModeGlyph(Graphics graphics, Rectangle area)
    {
        DrawHeaderButtonChrome(graphics, area, modeHover, false);
        var fg = modeHover ? Theme.Text : Theme.TextSecondary;
        using var pen = new Pen(fg, 1.4f);
        using var brush = new SolidBrush(fg);
        var cx = area.Width / 2;
        var cy = area.Height / 2;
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
                graphics.FillEllipse(brush, cx - 6, y, 2.5f, 2.5f);
                graphics.DrawLine(pen, cx - 1, y + 1, cx + 6, y + 1);
            }
        }
    }

    private void DrawPinGlyph(Graphics graphics, Rectangle area)
    {
        DrawHeaderButtonChrome(graphics, area, pinHover, !pinned);
        var fg = !pinned ? Theme.Blue : pinHover ? Theme.Text : Theme.TextSecondary;
        using var pen = new Pen(fg, 1.4f);
        using var brush = new SolidBrush(fg);
        graphics.TranslateTransform(area.Width / 2f, area.Height / 2f);
        graphics.RotateTransform(pinned ? 45f : 0f);
        var head = new RectangleF(-3f, -6f, 6f, 4.5f);
        if (pinned)
        {
            graphics.FillEllipse(brush, head);
            graphics.FillPolygon(brush, [new PointF(-1.6f, -2f), new PointF(1.6f, -2f), new PointF(0f, 6f)]);
        }
        else
        {
            graphics.DrawEllipse(pen, head);
            graphics.DrawLine(pen, 0, -1.5f, 0, 6f);
        }
        graphics.ResetTransform();
    }

    internal AgentSidebar()
    {
        DoubleBuffered = true;
        TabStop = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.Selectable, true);

        modeButton.FlatAppearance.BorderSize = 0;
        pinButton.FlatAppearance.BorderSize = 0;
        modeButton.Click += (_, _) => ModeToggleRequested?.Invoke();
        pinButton.Click += (_, _) => PinToggleRequested?.Invoke();
        modeButton.MouseEnter += (_, _) => { modeHover = true; modeButton.Invalidate(); };
        modeButton.MouseLeave += (_, _) => { modeHover = false; modeButton.Invalidate(); };
        pinButton.MouseEnter += (_, _) => { pinHover = true; pinButton.Invalidate(); };
        pinButton.MouseLeave += (_, _) => { pinHover = false; pinButton.Invalidate(); };
        modeButton.Paint += (_, pe) => DrawModeGlyph(pe.Graphics, modeButton.ClientRectangle);
        pinButton.Paint += (_, pe) => DrawPinGlyph(pe.Graphics, pinButton.ClientRectangle);
        UpdateHeaderTooltips();

        Controls.Add(modeButton);
        Controls.Add(pinButton);
        LayoutHeaderButtons();
        Resize += (_, _) => { LayoutHeaderButtons(); UpdateScrollSize(); };

        BackColor = Theme.Background;
        Width = 248;
        Dock = DockStyle.Fill;
        Cursor = Cursors.Default;
        AutoScroll = true;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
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
        UpdateScrollSize();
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

    private void UpdateScrollSize()
    {
        AutoScrollMinSize = new Size(0, HeaderHeightPx + CardPaddingPx + entries.Length * (CardHeight() + CardGapPx) + CardPaddingPx);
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
        if (compact) return U(44);
        var width = Math.Max(U(120), ClientSize.Width - CardPaddingPx * 2);
        var thumb = (int)((width - U(16)) * 9 / 16.0);
        return U(8) + thumb + U(8) + U(22) + U(18) + U(10);
    }

    private Rectangle CardBounds(int index)
    {
        var width = Math.Max(U(100), ClientSize.Width - CardPaddingPx * 2 - 1);
        var height = CardHeight();
        return new Rectangle(CardPaddingPx, HeaderHeightPx + CardPaddingPx + index * (height + CardGapPx) + AutoScrollPosition.Y, width, height);
    }

    private Rectangle ThumbBounds(Rectangle card)
    {
        var inset = U(8);
        var w = Math.Max(1, card.Width - inset * 2);
        var h = Math.Max(1, (int)(w * 9 / 16.0));
        return new Rectangle(card.X + inset, card.Y + inset, w, h);
    }

    private Rectangle ActionBounds(Rectangle card)
    {
        var thumb = ThumbBounds(card);
        var w = U(58);
        var h = U(24);
        return new Rectangle(thumb.Right - w - U(6), thumb.Top + U(6), w, h);
    }

    private Rectangle CompactActionBounds(Rectangle card)
    {
        var w = U(54);
        var h = U(24);
        return new Rectangle(card.Right - w - U(8), card.Y + (card.Height - h) / 2, w, h);
    }

    private int HitTestIndex(Point point)
    {
        if (point.Y < HeaderHeightPx) return -1;
        for (var i = 0; i < entries.Length; i++)
            if (CardBounds(i).Contains(point)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var idx = HitTestIndex(e.Location);
        var hit = idx >= 0 ? entries[idx].AgentId : null;
        var overAction = false;
        if (idx >= 0)
        {
            var action = ActionFor(entries[idx].Phase);
            if (action is not null)
            {
                var zone = compact ? CompactActionBounds(CardBounds(idx)) : ActionBounds(CardBounds(idx));
                overAction = zone.Contains(e.Location);
            }
        }
        Cursor = hit is not null ? Cursors.Hand : Cursors.Default;
        if (hit == hovered && overAction == hoveredAction) return;
        hovered = hit;
        hoveredAction = overAction;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hovered is null && !hoveredAction) return;
        hovered = null;
        hoveredAction = false;
        Cursor = Cursors.Default;
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (entries.Length == 0) return;
        var currentIndex = Array.FindIndex(entries, item => string.Equals(item.AgentId, selected, StringComparison.Ordinal));
        if (e.KeyCode == Keys.Down)
        {
            var next = currentIndex < 0 ? 0 : Math.Min(entries.Length - 1, currentIndex + 1);
            SelectionChanged?.Invoke(entries[next].AgentId);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Up)
        {
            var prev = currentIndex <= 0 ? 0 : currentIndex - 1;
            SelectionChanged?.Invoke(entries[prev].AgentId);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Enter && currentIndex >= 0 && entries[currentIndex].Phase == -1)
        {
            ActionRequested?.Invoke(entries[currentIndex].AgentId, "start");
            e.Handled = true;
        }
    }

    private static string? ActionFor(int phase) => phase switch
    {
        -1 => "start",
        6 or 2 or 3 or 5 => "stop",
        _ => null
    };

    private static string ShortName(string agentId) =>
        agentId.StartsWith("backdesk-", StringComparison.Ordinal) ? agentId["backdesk-".Length..] : agentId;

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        Focus();
        var idx = HitTestIndex(e.Location);
        if (idx < 0) return;
        var entry = entries[idx];

        if (e.Button == MouseButtons.Right)
        {
            ShowCardContextMenu(entry, e.Location);
            return;
        }
        if (e.Button != MouseButtons.Left) return;

        var action = ActionFor(entry.Phase);
        var zone = compact ? CompactActionBounds(CardBounds(idx)) : ActionBounds(CardBounds(idx));
        if (action is not null && string.Equals(hovered, entry.AgentId, StringComparison.Ordinal) && zone.Contains(e.Location))
        {
            ActionRequested?.Invoke(entry.AgentId, action);
            return;
        }
        SelectionChanged?.Invoke(entry.AgentId);
    }

    private void ShowCardContextMenu(CoreAgentMonitor.Entry entry, Point location)
    {
        cardMenu.Items.Clear();
        var name = ShortName(entry.AgentId);
        cardMenu.Items.Add($"切换到 {name}", null, (_, _) => SelectionChanged?.Invoke(entry.AgentId));

        var action = ActionFor(entry.Phase);
        if (action == "start")
            cardMenu.Items.Add("启动桌面", null, (_, _) => ActionRequested?.Invoke(entry.AgentId, "start"));
        else if (action == "stop")
        {
            var stopItem = cardMenu.Items.Add("结束桌面…", null, (_, _) => ActionRequested?.Invoke(entry.AgentId, "stop"));
            stopItem.ForeColor = Theme.Red;
        }

        cardMenu.Items.Add(new ToolStripSeparator());
        cardMenu.Items.Add("复制 Agent ID", null, (_, _) =>
        {
            try
            {
                Clipboard.SetText(entry.AgentId);
                NoticeRequested?.Invoke($"已复制 Agent ID：{entry.AgentId}");
            }
            catch { }
        });
        cardMenu.Show(this, location);
    }

    internal static (string Text, Color Color) PhaseBadge(int phase) => phase switch
    {
        -1 => ("未启动", Theme.Muted),
        6 => ("运行中", Theme.Green),
        2 or 3 or 5 => ("启动中", Theme.Blue),
        10 => ("停止中", Theme.Amber),
        11 => ("故障", Theme.Red),
        _ => ("未知", Theme.Muted)
    };

    private static (Color Fill, Color Border, Color Text) BadgeColors(int phase) => phase switch
    {
        6 => (Theme.GreenSoft, Theme.GreenBorder, Theme.Green),
        2 or 3 or 5 => (Theme.BlueSoft, Theme.BlueBorder, Theme.Blue),
        10 => (Theme.AmberSoft, Theme.AmberBorder, Theme.Amber),
        11 => (Theme.RedSoft, Theme.RedBorder, Theme.Red),
        _ => (Theme.SurfaceHover, Theme.Border, Theme.Muted)
    };

    private void LayoutHeaderButtons()
    {
        var btnSize = U(26);
        modeButton.Size = new Size(btnSize, btnSize);
        pinButton.Size = new Size(btnSize, btnSize);
        var top = (HeaderHeightPx - btnSize) / 2;
        pinButton.Location = new Point(Math.Max(0, ClientSize.Width - btnSize - U(8)), top);
        modeButton.Location = new Point(Math.Max(0, pinButton.Left - btnSize - U(4)), top);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        // Right boundary divider
        using (var dividerPen = new Pen(Theme.Border, 1f))
            g.DrawLine(dividerPen, ClientSize.Width - 1, 0, ClientSize.Width - 1, ClientSize.Height);

        // Clip scrollable card region below fixed header
        var bodyState = g.Save();
        g.SetClip(new Rectangle(0, HeaderHeightPx, Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - HeaderHeightPx)));
        PaintBody(g);
        g.Restore(bodyState);

        // Paint fixed header on top so scrolling cards never bleed over it
        PaintHeader(g);
    }

    private void PaintHeader(Graphics g)
    {
        var headerRect = new Rectangle(0, 0, Math.Max(0, ClientSize.Width - 1), HeaderHeightPx);
        using (var bg = new SolidBrush(Theme.Background))
            g.FillRectangle(bg, headerRect);
        using (var linePen = new Pen(Theme.Border, 1f))
            g.DrawLine(linePen, 0, HeaderHeightPx - 1, ClientSize.Width - 1, HeaderHeightPx - 1);

        var titleFont = Theme.UiFont(9f, FontStyle.Bold);
        var titleText = "工作空间";
        var titleX = CardPaddingPx;
        var titleWidth = TextRenderer.MeasureText(g, titleText, titleFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        TextRenderer.DrawText(g, titleText, titleFont, new Rectangle(titleX, 0, titleWidth, HeaderHeightPx), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

        // Running count badge
        var runningCount = entries.Count(item => item.Phase == 6);
        var countText = runningCount > 0 ? $"{runningCount} 运行中" : entries.Length > 0 ? $"{entries.Length} 项" : "0";
        var badgeFont = Theme.UiFont(7.75f, FontStyle.Bold);
        var badgeTextSize = TextRenderer.MeasureText(g, countText, badgeFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        var badgeW = badgeTextSize.Width + U(14);
        var badgeH = U(20);
        var badgeX = titleX + titleWidth + U(8);
        var maxBadgeRight = modeButton.Left - U(6);
        if (badgeX + badgeW <= maxBadgeRight)
        {
            var badgeRect = new RectangleF(badgeX, (HeaderHeightPx - badgeH) / 2f, badgeW, badgeH);
            using var badgePath = Theme.RoundedRect(badgeRect, badgeH / 2f);
            using var badgeFill = new SolidBrush(runningCount > 0 ? Theme.GreenSoft : Theme.SurfaceHover);
            using var badgeBorder = new Pen(runningCount > 0 ? Theme.GreenBorder : Theme.Border, 1f);
            g.FillPath(badgeFill, badgePath);
            g.DrawPath(badgeBorder, badgePath);
            TextRenderer.DrawText(g, countText, badgeFont, Rectangle.Round(badgeRect), runningCount > 0 ? Theme.Green : Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }
    }

    private void PaintBody(Graphics g)
    {
        if (!serviceReachable)
        {
            PaintNoticeBox(g, "SessionCore 服务未响应", "请点击顶部「后端管理」检查服务状态或修复连接。", Theme.RedSoft, Theme.RedBorder, Theme.Red);
            return;
        }
        if (entries.Length == 0)
        {
            PaintNoticeBox(g, "暂无桌面现场", "点击主窗口「启动桌面」，或让 AI 通过 MCP 拉起会话，现场将自动出现在此处。", Theme.Surface, Theme.Border, Theme.TextSecondary);
            return;
        }

        for (var i = 0; i < entries.Length; i++)
        {
            var bounds = CardBounds(i);
            if (bounds.Bottom < HeaderHeightPx || bounds.Top > ClientSize.Height) continue;
            PaintCard(g, entries[i], bounds);
        }
    }

    private void PaintNoticeBox(Graphics g, string title, string detail, Color fill, Color border, Color titleColor)
    {
        var box = new Rectangle(CardPaddingPx, HeaderHeightPx + CardPaddingPx, Math.Max(U(100), ClientSize.Width - CardPaddingPx * 2 - 1), U(116));
        using (var path = Theme.RoundedRect(box, Theme.ScaleF(this, 10f)))
        {
            using var bg = new SolidBrush(fill);
            using var pen = new Pen(border, 1f);
            g.FillPath(bg, path);
            g.DrawPath(pen, path);
        }
        var inner = new Rectangle(box.X + U(12), box.Y + U(14), box.Width - U(24), U(22));
        TextRenderer.DrawText(g, title, Theme.UiFont(9f, FontStyle.Bold), inner, titleColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        var bodyRect = new Rectangle(box.X + U(12), box.Y + U(40), box.Width - U(24), box.Height - U(50));
        TextRenderer.DrawText(g, detail, Theme.UiFont(8.25f), bodyRect, Theme.Muted,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
    }

    private void PaintCard(Graphics g, CoreAgentMonitor.Entry entry, Rectangle bounds)
    {
        var isSelected = string.Equals(entry.AgentId, selected, StringComparison.Ordinal);
        var isHovered = string.Equals(entry.AgentId, hovered, StringComparison.Ordinal);
        var radius = Theme.ScaleF(this, compact ? 8f : 10f);
        var fill = isSelected ? Theme.BlueSoft : isHovered ? Color.FromArgb(250, 252, 255) : Theme.Surface;
        var borderColor = isSelected ? Theme.Blue : isHovered ? Theme.BorderStrong : Theme.Border;

        using (var path = Theme.RoundedRect(bounds, radius))
        {
            using (var cardBrush = new SolidBrush(fill))
                g.FillPath(cardBrush, path);

            if (isSelected)
            {
                var clipState = g.Save();
                g.SetClip(path);
                using var barBrush = new SolidBrush(Theme.Blue);
                g.FillRectangle(barBrush, bounds.X, bounds.Y, Theme.ScaleF(this, 3.5f), bounds.Height);
                g.Restore(clipState);
            }

            using var borderPen = new Pen(borderColor, isSelected ? 1.5f : 1f);
            g.DrawPath(borderPen, path);
        }

        var badge = PhaseBadge(entry.Phase);
        var shortId = ShortName(entry.AgentId);

        if (compact)
        {
            var dotSize = U(8);
            var dotX = bounds.X + U(12);
            using (var dotBrush = new SolidBrush(badge.Color))
                g.FillEllipse(dotBrush, dotX, bounds.Y + (bounds.Height - dotSize) / 2f, dotSize, dotSize);

            var actionC = ActionFor(entry.Phase);
            var showAction = actionC is not null && isHovered;
            var rightReserve = showAction ? U(68) : U(10);
            var textX = dotX + dotSize + U(8);
            var labelRect = new Rectangle(textX, bounds.Y + U(5), Math.Max(10, bounds.Right - textX - rightReserve), U(18));
            TextRenderer.DrawText(g, shortId, Theme.MonoFont(8.75f, isSelected ? FontStyle.Bold : FontStyle.Regular), labelRect, Theme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            var subText = entry.SessionId is uint sid ? $"会话 {sid} · {badge.Text}" : badge.Text;
            var subRect = new Rectangle(textX, bounds.Y + U(23), Math.Max(10, bounds.Right - textX - rightReserve), U(15));
            TextRenderer.DrawText(g, subText, Theme.UiFont(7.75f), subRect, entry.Phase == 11 ? Theme.Red : Theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            if (showAction)
                PaintActionPill(g, CompactActionBounds(bounds), actionC!, false);
            return;
        }

        // Thumbnail region with rounded clip
        var thumbArea = ThumbBounds(bounds);
        var image = entry.Phase == 6 ? ThumbnailFor(entry) : null;
        using (var thumbPath = Theme.RoundedRect(thumbArea, Theme.ScaleF(this, 6f)))
        {
            var clipState = g.Save();
            g.SetClip(thumbPath);
            using (var thumbBrush = new SolidBrush(Theme.Canvas))
                g.FillRectangle(thumbBrush, thumbArea);

            if (image is not null)
            {
                var fit = DesktopHost.FitDesktop(thumbArea.Size, image.Size, true);
                fit.Offset(thumbArea.Location);
                g.DrawImage(image, fit);
            }
            else
            {
                var iconSize = U(20);
                var iconColor = entry.Phase == 11 ? Color.FromArgb(248, 113, 113) : entry.Phase == 6 ? Color.FromArgb(110, 231, 183) : Color.FromArgb(100, 116, 139);
                AppIcons.Draw(g, AppIcon.Monitor, new Rectangle(thumbArea.X + (thumbArea.Width - iconSize) / 2, thumbArea.Y + thumbArea.Height / 2 - iconSize + U(2), iconSize, iconSize), iconColor);
                var placeholder = entry.Phase switch
                {
                    6 => "正在获取预览…",
                    2 or 3 or 5 => "正在准备画面…",
                    10 => "正在结束…",
                    11 => "桌面异常",
                    _ => "未启动"
                };
                TextRenderer.DrawText(g, placeholder, Theme.UiFont(7.75f),
                    new Rectangle(thumbArea.X + U(6), thumbArea.Y + thumbArea.Height / 2 + U(4), thumbArea.Width - U(12), U(18)),
                    Theme.CanvasMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            }

            // Floating top-right action pill while hovered
            var action = ActionFor(entry.Phase);
            if (action is not null && isHovered)
                PaintActionPill(g, ActionBounds(bounds), action, true);

            g.Restore(clipState);
            using var thumbBorder = new Pen(Color.FromArgb(40, 15, 23, 42), 1f);
            g.DrawPath(thumbBorder, thumbPath);
        }

        // Info rows below thumbnail
        var textTop = thumbArea.Bottom + U(8);
        var pillColors = BadgeColors(entry.Phase);
        var pillFont = Theme.UiFont(7.5f, FontStyle.Bold);
        var pillTextW = TextRenderer.MeasureText(g, badge.Text, pillFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        var pillW = pillTextW + U(12);
        var pillH = U(18);
        var pillRect = new Rectangle(bounds.Right - pillW - U(8), textTop + U(1), pillW, pillH);
        using (var pillPath = Theme.RoundedRect(pillRect, pillH / 2f))
        {
            using var pFill = new SolidBrush(pillColors.Fill);
            using var pBorder = new Pen(pillColors.Border, 1f);
            g.FillPath(pFill, pillPath);
            g.DrawPath(pBorder, pillPath);
        }
        TextRenderer.DrawText(g, badge.Text, pillFont, pillRect, pillColors.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

        var dot = U(7);
        var nameLeft = bounds.X + U(10);
        using (var dotBrush = new SolidBrush(badge.Color))
            g.FillEllipse(dotBrush, nameLeft, textTop + (U(20) - dot) / 2f, dot, dot);

        var idRect = new Rectangle(nameLeft + dot + U(6), textTop, Math.Max(10, pillRect.Left - (nameLeft + dot + U(10))), U(20));
        TextRenderer.DrawText(g, shortId, Theme.MonoFont(8.75f, FontStyle.Bold), idRect, Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        var info = (entry.SessionId is uint sessionId ? "会话 " + sessionId : "")
            + (entry.SessionId is uint && !string.IsNullOrEmpty(entry.InstanceName) ? " · " : "")
            + (entry.InstanceName ?? "");
        if (info.Length == 0) info = entry.Phase == 11 ? "启动失败，点击查看详情" : "点击选中以管理";
        var infoRect = new Rectangle(nameLeft + dot + U(6), textTop + U(20), Math.Max(10, bounds.Width - U(26)), U(16));
        TextRenderer.DrawText(g, info, Theme.UiFont(7.75f), infoRect, entry.Phase == 11 ? Theme.Red : Theme.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    private void PaintActionPill(Graphics g, Rectangle zone, string action, bool onDarkThumb)
    {
        var destructive = action == "stop";
        Color fill;
        Color fg;
        Color border;
        if (onDarkThumb)
        {
            fill = destructive
                ? (hoveredAction ? Color.FromArgb(245, 185, 28, 28) : Color.FromArgb(225, 220, 38, 38))
                : (hoveredAction ? Color.FromArgb(245, 29, 78, 216) : Color.FromArgb(225, 37, 99, 235));
            fg = Color.White;
            border = Color.FromArgb(140, 255, 255, 255);
        }
        else
        {
            fill = destructive ? (hoveredAction ? Theme.Red : Theme.RedSoft) : (hoveredAction ? Theme.Blue : Theme.BlueSoft);
            fg = hoveredAction ? Color.White : (destructive ? Theme.Red : Theme.Blue);
            border = destructive ? Theme.RedBorder : Theme.BlueBorder;
        }

        using (var path = Theme.RoundedRect(zone, zone.Height / 2f))
        {
            using var fillBrush = new SolidBrush(fill);
            using var edgePen = new Pen(border, 1f);
            g.FillPath(fillBrush, path);
            g.DrawPath(edgePen, path);
        }
        var label = action == "start" ? "启动" : "结束";
        TextRenderer.DrawText(g, label, Theme.UiFont(8f, FontStyle.Bold), zone, fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tips.Dispose();
            cardMenu.Dispose();
            foreach (var image in images.Values) image.Dispose();
            images.Clear();
            imageSources.Clear();
        }
        base.Dispose(disposing);
    }
}
