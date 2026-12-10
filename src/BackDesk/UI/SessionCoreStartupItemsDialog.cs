using BackDesk.Runtime;
using BackDesk.Runtime.SessionCore;

namespace BackDesk.UI;

internal sealed class SessionCoreStartupItemsDialog : Form
{
    private readonly CheckBox _suppressRun;
    private readonly CheckBox _suppressRunOnce;
    private readonly ListView _items;
    private readonly Label _status;
    private readonly ActionButton _save;
    private readonly ActionButton _refresh;
    private SessionCoreStartupItemsSnapshot? _snapshot;
    private bool _busy;

    internal SessionCoreStartupItemsDialog()
    {
        Theme.Style(this, "Core 启动项", new Size(980, 640));
        MinimumSize = new Size(820, 540);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(16),
            BackColor = Theme.Background
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));

        var explanation = Theme.Label("选择允许在 Core 桌面中运行的启动项。未勾选的项目会在 Core 中被阻止运行；这些设置不会影响主用户。Run/RunOnce 总开关优先，允许单个 Run 项前需要关闭对应总开关。", 9f, Theme.Muted);
        explanation.MaximumSize = new Size(900, 0);

        var policyPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(0, 10, 0, 8),
            Margin = Padding.Empty
        };
        _suppressRun = new CheckBox
        {
            Text = "禁用 Windows Run 启动项（推荐）",
            AutoSize = true,
            ForeColor = Theme.Text,
            Margin = new Padding(0, 4, 24, 4)
        };
        _suppressRunOnce = new CheckBox
        {
            Text = "禁用 Windows RunOnce 启动项（推荐）",
            AutoSize = true,
            ForeColor = Theme.Text,
            Margin = new Padding(0, 4, 0, 4)
        };
        policyPanel.Controls.Add(_suppressRun);
        policyPanel.Controls.Add(_suppressRunOnce);

        _items = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            GridLines = true,
            MultiSelect = false,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle
        };
        _items.Columns.Add("名称", 190);
        _items.Columns.Add("来源", 130);
        _items.Columns.Add("目标程序", 370);
        _items.Columns.Add("触发位置", 250);
        _items.Columns.Add("状态", 96);

        _status = Theme.Label("正在读取启动项…", 9f, Theme.Muted);
        _status.Margin = new Padding(0, 8, 0, 0);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 8, 0, 0),
            Margin = Padding.Empty
        };
        var close = new ActionButton(AppIcon.Close, "", (_, _) => Close()) { AccessibleName = "关闭" };
        _save = new ActionButton(AppIcon.Save, "保存", async (_, _) => await SaveAsync(), primary: true);
        _refresh = new ActionButton(AppIcon.Refresh, "", async (_, _) => await RefreshAsync()) { AccessibleName = "刷新" };
        var tips = new ToolTip();
        tips.SetToolTip(close, "关闭");
        tips.SetToolTip(_refresh, "刷新");
        buttons.Controls.Add(close);
        buttons.Controls.Add(_save);
        buttons.Controls.Add(_refresh);

        root.Controls.Add(explanation, 0, 0);
        root.Controls.Add(policyPanel, 0, 1);
        root.Controls.Add(_items, 0, 2);
        root.Controls.Add(_status, 0, 3);
        root.Controls.Add(buttons, 0, 4);
        Controls.Add(root);

        Shown += async (_, _) => await RefreshAsync();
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
            SetBusy(false, snapshot.Items.Length == 0 ? "没有检测到可配置的启动项。" : "已加载 " + snapshot.Items.Length + " 个启动项" + (snapshot.Items.Any(item => item.BlockError is not null) ? "，其中 " + snapshot.Items.Count(item => item.BlockError is not null) + " 个项目无法管理" : "") + "。勾选表示允许。");
        }
        catch (Exception error)
        {
            SetBusy(false, "读取失败：" + error.Message, isError: true);
        }
    }

    private async Task SaveAsync()
    {
        if (_busy || _snapshot is null) return;
        SetBusy(true, "正在保存…");
        try
        {
            var allowed = _items.Items.Cast<ListViewItem>()
                .Where(row => row.Checked)
                .Select(row => ((SessionCoreStartupItem)row.Tag!).Id)
                .ToArray();
            var configuration = _snapshot.Configuration with
            {
                SuppressRunStartupEntries = _suppressRun.Checked,
                SuppressRunOnceStartupEntries = _suppressRunOnce.Checked,
                AllowedStartupItems = allowed
            };
            await using var client = CoreAgentClient.TryCreate()
                ?? throw new InvalidOperationException("当前后端不是 Core。");
            var snapshot = await client.SaveStartupItemsAsync(configuration, CancellationToken.None);
            LoadSnapshot(snapshot);
            SetBusy(false, "已保存。正在运行的程序不会关闭；新的 Core 登录会使用此配置。");
        }
        catch (Exception error)
        {
            SetBusy(false, "保存失败：" + error.Message, isError: true);
        }
    }

    private void LoadSnapshot(SessionCoreStartupItemsSnapshot snapshot)
    {
        _snapshot = snapshot;
        _suppressRun.Checked = snapshot.Configuration.SuppressRunStartupEntries;
        _suppressRunOnce.Checked = snapshot.Configuration.SuppressRunOnceStartupEntries;
        _items.BeginUpdate();
        try
        {
            _items.Items.Clear();
            foreach (var item in snapshot.Items)
            {
                var row = new ListViewItem(item.Name)
                {
                    Checked = item.Allowed,
                    Tag = item,
                    ToolTipText = item.TargetPath
                };
                row.SubItems.Add(SourceName(item.Source));
                row.SubItems.Add(item.TargetPath);
                row.SubItems.Add(item.Location);
                row.SubItems.Add(item.BlockError is not null ? "无法管理" : item.Allowed ? "允许" : "阻止");
                if (item.BlockError is not null) row.ToolTipText += "\nBackDesk 无法管理此项目。";
                _items.Items.Add(row);
            }
        }
        finally { _items.EndUpdate(); }
    }

    private void SetBusy(bool busy, string message, bool isError = false)
    {
        _busy = busy;
        _save.Enabled = !busy && _snapshot is not null;
        _refresh.Enabled = !busy;
        _items.Enabled = !busy;
        _suppressRun.Enabled = !busy;
        _suppressRunOnce.Enabled = !busy;
        _status.Text = message;
        _status.ForeColor = isError ? Theme.Red : Theme.Muted;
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
}
