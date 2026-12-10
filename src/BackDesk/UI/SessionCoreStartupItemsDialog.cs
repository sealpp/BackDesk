using BackDesk.Runtime;
using BackDesk.Runtime.SessionCore;

namespace BackDesk.UI;

internal sealed class SessionCoreStartupItemsDialog : Form
{
    private readonly ToggleSwitch _suppressRun;
    private readonly ToggleSwitch _suppressRunOnce;
    private readonly ModernTextBox _search = new() { PlaceholderText = "搜索名称、目标程序或来源…", Height = 34, Width = 280 };
    private readonly SegmentedControl _filter = new() { Height = 34, Width = 310 };
    private readonly Label _countLabel = Theme.Label("", 8.5f, Theme.Muted);
    private readonly StatusPill _dirtyPill = new() { Visible = false };
    private readonly BufferedListView _items;
    private readonly Label _status;
    private readonly ActionButton _save;
    private readonly ActionButton _refresh;
    private readonly ToolTip _tips = new() { InitialDelay = 300, AutoPopDelay = 4000 };
    private readonly HashSet<string> _allowedIds = new(StringComparer.Ordinal);
    private SessionCoreStartupItemsSnapshot? _snapshot;
    private bool _busy;
    private bool _populating;
    private bool _dirty;

    internal SessionCoreStartupItemsDialog()
    {
        SuspendLayout();
        Theme.Style(this, "Core 启动项管理", new Size(1040, 690), Theme.Background);
        MinimumSize = new Size(860, 560);
        StartPosition = FormStartPosition.CenterParent;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(20, 16, 20, 16),
            BackColor = Theme.Background
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));

        // Header
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 12) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var titleStack = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        var title = Theme.Label("Core 会话启动项", 12f, Theme.Text, FontStyle.Bold);
        var explanation = Theme.Label("勾选表示允许该程序在 Core 桌面中随登录启动；未勾选将仅对 Core 受管账户阻止执行，不影响主用户。", 8.5f, Theme.TextSecondary);
        explanation.Margin = new Padding(0, 3, 0, 0);
        titleStack.Controls.Add(title, 0, 0);
        titleStack.Controls.Add(explanation, 0, 1);

        _dirtyPill.ApplyTone("有未保存更改", Theme.Amber, Theme.AmberSoft, Theme.AmberBorder, Theme.Amber);
        _dirtyPill.Anchor = AnchorStyles.Right;
        header.Controls.Add(titleStack, 0, 0);
        header.Controls.Add(_dirtyPill, 1, 0);

        // Policy Card
        var policyCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            Padding = new Padding(16, 12, 16, 10),
            Margin = new Padding(0, 0, 0, 12)
        };
        var policyLayout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        var policyRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
        _suppressRun = new ToggleSwitch { Text = "禁用 Windows Run 启动项（推荐）", Margin = new Padding(0, 0, 28, 4) };
        _suppressRunOnce = new ToggleSwitch { Text = "禁用 Windows RunOnce 启动项（推荐）", Margin = new Padding(0, 0, 0, 4) };
        _suppressRun.CheckedChanged += (_, _) => MarkDirty();
        _suppressRunOnce.CheckedChanged += (_, _) => MarkDirty();
        policyRow.Controls.Add(_suppressRun);
        policyRow.Controls.Add(_suppressRunOnce);
        var policyNote = Theme.Label("Run / RunOnce 总开关优先级更高；若需要单独放行某个 Run 项，请先关闭上方对应总开关。", 8.25f, Theme.Muted);
        policyNote.Margin = new Padding(0, 4, 0, 0);
        policyLayout.Controls.Add(policyRow, 0, 0);
        policyLayout.Controls.Add(policyNote, 0, 1);
        policyCard.Controls.Add(policyLayout);

        // Search & Filter Toolbar
        var filterBar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 10) };
        filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _search.Margin = new Padding(0, 0, 12, 0);
        _search.TextChanged += (_, _) => RebuildListView();
        _filter.SetItems("全部", "已允许", "已阻止", "无法管理");
        _filter.Margin = new Padding(0, 0, 12, 0);
        _filter.SelectedIndexChanged += (_, _) => RebuildListView();
        _countLabel.Anchor = AnchorStyles.Right;
        _countLabel.Margin = Padding.Empty;

        filterBar.Controls.Add(_search, 0, 0);
        filterBar.Controls.Add(_filter, 1, 0);
        filterBar.Controls.Add(_countLabel, 2, 0);

        // ListView inside rounded card
        var listCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            CornerRadius = 10,
            Padding = new Padding(2, 2, 2, 2),
            Margin = Padding.Empty
        };
        _items = new BufferedListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            GridLines = false,
            MultiSelect = false,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Font = Theme.UiFont(9f),
            BorderStyle = BorderStyle.None,
            ShowItemToolTips = true
        };
        _items.Columns.Add("名称", 210);
        _items.Columns.Add("来源", 140);
        _items.Columns.Add("目标程序", 360);
        _items.Columns.Add("触发位置", 200);
        _items.Columns.Add("状态", 88);
        _items.ItemChecked += OnItemChecked;
        listCard.Controls.Add(_items);

        _status = Theme.Label("正在读取启动项…", 8.75f, Theme.Muted);
        _status.Margin = new Padding(2, 10, 0, 0);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 10, 0, 0),
            Margin = Padding.Empty
        };
        var close = new ActionButton(AppIcon.Close, "关闭", (_, _) => Close()) { AutoSize = true, Margin = Padding.Empty, AccessibleName = "关闭" };
        _save = new ActionButton(AppIcon.Save, "保存配置", async (_, _) => await SaveAsync(), primary: true) { AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
        _refresh = new ActionButton(AppIcon.Refresh, "刷新", async (_, _) => await RefreshAsync()) { AutoSize = true, Margin = new Padding(0, 0, 8, 0), AccessibleName = "刷新" };
        _tips.SetToolTip(close, "关闭窗口");
        _tips.SetToolTip(_refresh, "重新扫描启动项");
        buttons.Controls.Add(close);
        buttons.Controls.Add(_save);
        buttons.Controls.Add(_refresh);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(policyCard, 0, 1);
        root.Controls.Add(filterBar, 0, 2);
        root.Controls.Add(listCard, 0, 3);
        root.Controls.Add(_status, 0, 4);
        root.Controls.Add(buttons, 0, 5);
        Controls.Add(root);

        CancelButton = close;
        ResumeLayout(true);
        Shown += async (_, _) => await RefreshAsync();
    }

    private void MarkDirty()
    {
        if (_populating || _snapshot is null) return;
        _dirty = true;
        _dirtyPill.Visible = true;
    }

    private void OnItemChecked(object? sender, ItemCheckedEventArgs e)
    {
        if (_populating || e.Item.Tag is not SessionCoreStartupItem item) return;
        if (e.Item.Checked) _allowedIds.Add(item.Id);
        else _allowedIds.Remove(item.Id);

        UpdateRowVisual(e.Item, item, e.Item.Checked);
        UpdateCounts();
        MarkDirty();
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        SetBusy(true, "正在读取启动项…");
        try
        {
            await using var client = CoreAgentClient.TryCreate()
                ?? throw new InvalidOperationException("当前后端不是 Core。");
            var snapshot = await client.StartupItemsAsync(CancellationToken.None);
            LoadSnapshot(snapshot);
            var unmanageable = snapshot.Items.Count(item => item.BlockError is not null);
            SetBusy(false, snapshot.Items.Length == 0
                ? "没有检测到可配置的第三方启动项。"
                : $"已加载 {snapshot.Items.Length} 个启动项" + (unmanageable > 0 ? $"，其中 {unmanageable} 个受系统保护无法阻断" : "") + "。");
        }
        catch (Exception error)
        {
            SetBusy(false, "读取失败：" + error.Message, isError: true);
        }
    }

    private async Task SaveAsync()
    {
        if (_busy || _snapshot is null) return;
        SetBusy(true, "正在保存配置…");
        try
        {
            var configuration = _snapshot.Configuration with
            {
                SuppressRunStartupEntries = _suppressRun.Checked,
                SuppressRunOnceStartupEntries = _suppressRunOnce.Checked,
                AllowedStartupItems = _allowedIds.ToArray()
            };
            await using var client = CoreAgentClient.TryCreate()
                ?? throw new InvalidOperationException("当前后端不是 Core。");
            var snapshot = await client.SaveStartupItemsAsync(configuration, CancellationToken.None);
            LoadSnapshot(snapshot);
            SetBusy(false, "配置已保存。正在运行的程序不会关闭，新的 Core 会话将按此配置启动。", isSuccess: true);
        }
        catch (Exception error)
        {
            SetBusy(false, "保存失败：" + error.Message, isError: true);
        }
    }

    private void LoadSnapshot(SessionCoreStartupItemsSnapshot snapshot)
    {
        _populating = true;
        try
        {
            _snapshot = snapshot;
            _dirty = false;
            _dirtyPill.Visible = false;
            _suppressRun.Checked = snapshot.Configuration.SuppressRunStartupEntries;
            _suppressRunOnce.Checked = snapshot.Configuration.SuppressRunOnceStartupEntries;
            _allowedIds.Clear();
            foreach (var item in snapshot.Items)
                if (item.Allowed) _allowedIds.Add(item.Id);
        }
        finally { _populating = false; }

        RebuildListView();
    }

    private void RebuildListView()
    {
        if (_snapshot is null) return;
        var keyword = _search.Text.Trim();
        var filterIndex = _filter.SelectedIndex;

        _populating = true;
        _items.BeginUpdate();
        try
        {
            _items.Items.Clear();
            int rowIndex = 0;
            foreach (var item in _snapshot.Items)
            {
                var allowed = _allowedIds.Contains(item.Id);
                var unmanageable = item.BlockError is not null;

                if (filterIndex == 1 && (unmanageable || !allowed)) continue;
                if (filterIndex == 2 && (unmanageable || allowed)) continue;
                if (filterIndex == 3 && !unmanageable) continue;

                var sourceText = SourceName(item.Source);
                if (keyword.Length > 0
                    && !item.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                    && !item.TargetPath.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                    && !sourceText.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                    && !item.Location.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var row = new ListViewItem(item.Name)
                {
                    Checked = allowed,
                    Tag = item,
                    UseItemStyleForSubItems = false,
                    BackColor = rowIndex % 2 == 1 ? Theme.SurfaceSubtle : Theme.Surface,
                    ToolTipText = item.TargetPath + (unmanageable ? "\nBackDesk 无法修改该文件的受保护权限。" : "")
                };
                row.SubItems.Add(new ListViewItem.ListViewSubItem(row, sourceText) { ForeColor = Theme.TextSecondary, BackColor = row.BackColor });
                row.SubItems.Add(new ListViewItem.ListViewSubItem(row, item.TargetPath) { ForeColor = Theme.Muted, BackColor = row.BackColor });
                row.SubItems.Add(new ListViewItem.ListViewSubItem(row, item.Location) { ForeColor = Theme.Muted, BackColor = row.BackColor });
                row.SubItems.Add(new ListViewItem.ListViewSubItem(row, "") { BackColor = row.BackColor });
                UpdateRowVisual(row, item, allowed);
                _items.Items.Add(row);
                rowIndex++;
            }
        }
        finally
        {
            _items.EndUpdate();
            _populating = false;
        }
        UpdateCounts();
    }

    private static void UpdateRowVisual(ListViewItem row, SessionCoreStartupItem item, bool allowed)
    {
        if (row.SubItems.Count < 5) return;
        var statusSub = row.SubItems[4];
        if (item.BlockError is not null)
        {
            statusSub.Text = "无法管理";
            statusSub.ForeColor = Theme.Amber;
        }
        else if (allowed)
        {
            statusSub.Text = "允许";
            statusSub.ForeColor = Theme.Green;
        }
        else
        {
            statusSub.Text = "已阻止";
            statusSub.ForeColor = Theme.Muted;
        }
    }

    private void UpdateCounts()
    {
        if (_snapshot is null) { _countLabel.Text = ""; return; }
        var total = _snapshot.Items.Length;
        var shown = _items.Items.Count;
        var allowedCount = _snapshot.Items.Count(item => item.BlockError is null && _allowedIds.Contains(item.Id));
        var blockedCount = _snapshot.Items.Count(item => item.BlockError is null && !_allowedIds.Contains(item.Id));
        _countLabel.Text = shown == total
            ? $"共 {total} 项 · {allowedCount} 允许 · {blockedCount} 阻止"
            : $"显示 {shown} / {total} 项 · {allowedCount} 允许 · {blockedCount} 阻止";
    }

    private void SetBusy(bool busy, string message, bool isError = false, bool isSuccess = false)
    {
        _busy = busy;
        _save.Enabled = !busy && _snapshot is not null;
        _refresh.Enabled = !busy;
        _items.Enabled = !busy;
        _suppressRun.Enabled = !busy;
        _suppressRunOnce.Enabled = !busy;
        _search.Enabled = !busy;
        _status.Text = message;
        _status.ForeColor = isError ? Theme.Red : isSuccess ? Theme.Green : Theme.Muted;
    }

    private static string SourceName(string source)
    {
        var parts = source.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(value => value switch
        {
            "scheduled-task" => "登录计划任务",
            "common-startup" => "公共启动文件夹",
            "machine-run" => "机器 Run",
            "machine-runonce" => "机器 RunOnce",
            _ => value
        });
        return string.Join(" + ", parts);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_dirty && !_busy && e.CloseReason == CloseReason.UserClosing)
        {
            if (!ConfirmDialog.Show(this, "放弃未保存更改", "当前启动项配置尚未保存。\n\n确定要关闭窗口并放弃更改吗？", "放弃更改", "继续编辑", destructive: true))
            {
                e.Cancel = true;
                return;
            }
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tips.Dispose();
        base.Dispose(disposing);
    }

    private sealed class BufferedListView : ListView
    {
        internal BufferedListView()
        {
            DoubleBuffered = true;
        }
    }
}
