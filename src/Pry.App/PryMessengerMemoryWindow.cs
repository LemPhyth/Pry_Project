using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;
using Pry.App.Services;

namespace Pry.App;

internal sealed class PryMessengerMemoryWindow : UserControl
{
    // 用户看得见的分组标题。写死在这里，源码门靠它们判"孤儿记忆有没有被单独摆出来"。
    private const string InUseLabel = "她正在用的";
    private const string OrphanedLabel = "依据已被你删掉的";
    private const string ConfirmDeleteId = "confirm_delete";

    private readonly PryBackendClient _api;
    private readonly CharacterSummaryResponse _character;
    // 列表数据源换成作用域感知的 details 读口，孤立的行才可能在管理面被看见（legacy 列表 SQL 带 status='active'）。
    private readonly ListBox _inUse = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly ListBox _orphaned = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly TextBox _search = new() { Watermark = "搜索记忆关键词…", FontSize = 13 };
    private readonly TextBox _kind = new() { Watermark = "类型，例如 fact" };
    private readonly TextBox _summary = new() { Watermark = "记忆内容", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120 };
    private readonly TextBox _tags = new() { Watermark = "标签，用逗号分隔" };
    private readonly Slider _importance = new() { Minimum = 0, Maximum = 1, TickFrequency = 0.1, Value = 0.5 };
    private readonly TextBlock _importanceReadout = new() { FontSize = 12, Foreground = PryVisualTheme.Get("Muted") };
    private readonly TextBlock _status = new() { Foreground = PryVisualTheme.Get("Muted"), FontSize = 12.5 };
    private readonly Button _keep;
    private readonly Button _save;
    private MemoryRecord? _selected;
    private MemoryDetailsResponse? _selectedOrphan;
    private readonly bool _narrator;
    private readonly TextBlock _provenance = new() { Text = "从左侧选择一条记忆查看详情与来源，或点击「+ 新建」手动录入。", TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 19, Foreground = PryVisualTheme.Get("Muted") };
    private readonly Button _next = new() { Content = "下一页（40 条）", IsEnabled = false };
    private long? _cursor;
    private int _loadVersion;

    public PryMessengerMemoryWindow(PryBackendClient api, CharacterSummaryResponse character) : this(api, character, false) { }
    public PryMessengerMemoryWindow(PryBackendClient api, CharacterSummaryResponse character, bool narrator)
    {
        _narrator = narrator;
        _api = api; _character = character; Background = PryVisualTheme.Get("Canvas");
        var add = Button("+ 新建", NewRecord, primary: true); add.CornerRadius = new CornerRadius(15);
        _save = Button("保存记忆", SaveAsync, true); _save.CornerRadius = new CornerRadius(15);
        var remove = Button("删除", DeleteAsync);
        _keep = Button("确认保留", KeepAsync, true); _keep.CornerRadius = new CornerRadius(15);
        _search.TextChanged += async (_, _) => await ReloadAsync(_search.Text);
        _inUse.SelectionChanged += (_, _) => SelectInUse(_inUse.SelectedItem as ListBoxItem);
        _orphaned.SelectionChanged += (_, _) => SelectOrphan(_orphaned.SelectedItem as ListBoxItem);
        _importance.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) _importanceReadout.Text = $"{_importance.Value:0.0}"; };
        _importanceReadout.Text = $"{_importance.Value:0.0}";

        var importanceHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        importanceHeader.Children.Add(new TextBlock { Text = "重要程度", FontSize = 12.5, FontWeight = FontWeight.Medium, Foreground = PryVisualTheme.Get("Muted") });
        Grid.SetColumn(_importanceReadout, 1);
        importanceHeader.Children.Add(_importanceReadout);

        var fields = new StackPanel
        {
            Spacing = 14, Margin = new Thickness(24, 20, 24, 28), MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Stretch,
            Children =
            {
                PryUi.Section(new StackPanel
                {
                    Spacing = 14,
                    Children =
                    {
                        PryUi.Heading("记忆详情"),
                        PryUi.InsetCard(_provenance),
                        PryUi.Field("类型", _kind),
                        PryUi.Field("内容", _summary),
                        PryUi.Field("标签", _tags),
                        new StackPanel { Spacing = 4, Children = { importanceHeader, _importance } }
                    }
                })
            }
        };
        remove.Classes.Add("danger");
        _status.TextWrapping = TextWrapping.Wrap;
        var actions = PryUi.Actions(_keep, remove, _save); actions.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = PryUi.Footer(new StackPanel { Spacing = 8, Children = { _status, actions } });
        var detail = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { new ScrollViewer { Content = fields }, footer } };
        Grid.SetRow(footer, 1);

        var column = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,2*,Auto,*"), Margin = new Thickness(16), RowSpacing = 8
        };
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { PryUi.Heading("长期记忆"), add } };
        Grid.SetColumn(add, 1);
        column.Children.Add(heading); column.Children.Add(_search);
        column.Children.Add(SectionLabel(InUseLabel, warning: false)); column.Children.Add(_inUse);
        column.Children.Add(SectionLabel(OrphanedLabel, warning: true)); column.Children.Add(_orphaned);
        for (var i = 0; i < column.Children.Count; i++) Grid.SetRow(column.Children[i], i);

        var sidebarHost = new Border
        {
            Background = PryVisualTheme.Get("Sidebar"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = column
        };
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("316,*"), Children = { sidebarHost, detail } };
        Grid.SetColumn(detail, 1);
        if (narrator)
        {
            var semantic = Button("语义搜索（可能使用远端向量）", SemanticSearchAsync);
            var first = Button("读取第一页", () => ReloadAsync(_search.Text));
            _next.Click += async (_, _) => await ReloadPageAsync(_search.Text, _cursor ?? 0);
            column.RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,2*,Auto,*");
            column.Children.Insert(2, PryUi.Hint("用户事实 · 关键词浏览只读数据库，每页最多 40 条"));
            column.Children.Insert(3, PryUi.Actions(first, _next, semantic));
            for (var i = 0; i < column.Children.Count; i++) Grid.SetRow(column.Children[i], i);
            Content = new TabControl
            {
                Padding = new Thickness(0),
                ItemsSource = new[]
                {
                    new TabItem { Header = "用户事实", Content = root },
                    new TabItem { Header = "角色资料与约定", Content = new NarrativeCognitionPanel(api, character.Id) }
                }
            };
        }
        else Content = root;
        SetEditable(false);
        AttachedToVisualTree += async (_, _) => await ReloadAsync();
    }

    private static Button Button(string text, Action action, bool primary = false) { var b = new Button { Content = text }; if (primary) b.Classes.Add("primary"); b.Click += (_, _) => action(); return b; }
    private static Button Button(string text, Func<Task> action, bool primary = false) { var b = new Button { Content = text }; if (primary) b.Classes.Add("primary"); b.Click += async (_, _) => await action(); return b; }
    private static Control SectionLabel(string text, bool warning) => new StackPanel
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        Margin = new Thickness(2, 6, 0, 2),
        Children = { PryUi.PillBadge(text, highlight: !warning, warning: warning) }
    };

    private static ListBoxItem Item(MemoryRecord record) => Row(record.Summary, $"{record.Kind} · 重要度 {record.Importance:0.0}", record);
    private static ListBoxItem OrphanItem(MemoryDetailsResponse detail) => Row(detail.Content, $"{detail.Kind} · {OrphanedLabel}", detail);
    private static ListBoxItem Row(string title, string subtitle, object tag) => new()
    {
        Tag = tag, Padding = new Thickness(11, 9), Margin = new Thickness(0, 2),
        Content = new StackPanel { Spacing = 3, Children =
        {
            new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = PryVisualTheme.Get("Muted"), TextTrimming = TextTrimming.CharacterEllipsis }
        } }
    };

    private async Task ReloadAsync(string? query = null)
    {
        if (_narrator) { await ReloadPageAsync(query); return; }
        try
        {
            var records = await _api.GetMemoriesAsync(_character.Id, query);
            var details = await _api.GetMemoryDetailsAsync(_character.Id);
            var orphans = details.Where(x => x.Status == "orphaned")
                .Where(x => string.IsNullOrWhiteSpace(query) || x.Content.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            _inUse.ItemsSource = records.Select(Item).ToArray();
            _orphaned.ItemsSource = orphans.Select(OrphanItem).ToArray();
            _status.Text = records.Count + orphans.Length == 0
                ? "没有符合条件的记忆"
                : $"{InUseLabel} {records.Count} 条 · {OrphanedLabel} {orphans.Length} 条";
        }
        catch (Exception ex) { _status.Text = $"读取失败：{ex.Message}"; }
    }

    private async Task ReloadPageAsync(string? query, long after = 0)
    {
        var version = ++_loadVersion; _next.IsEnabled = false;
        try
        {
            var page = await _api.GetMemoryPageAsync(_character.Id, after, 40, query);
            if (version != _loadVersion) return;
            if (page.Items.Any(x => x.CharacterId != _character.Id)) throw new InvalidDataException("记忆回执包含其他角色的资料。");
            _cursor = page.NextCursor;
            _inUse.ItemsSource = page.Items.Where(x => x.Status != "orphaned").Select(x => Row(x.Content,
                $"{x.Kind} · {NarrativeContinuityText.Origin(x.Origin)} · {NarrativeContinuityText.Status(x.Status)}", x)).ToArray();
            _orphaned.ItemsSource = page.Items.Where(x => x.Status == "orphaned").Select(OrphanItem).ToArray();
            _next.IsEnabled = _cursor is not null;
            _status.Text = $"本页 {page.Items.Count} 条用户事实；" + (_cursor is not null ? "还有下一页。" : "已到末页。");
        }
        catch (Exception ex) { if (version == _loadVersion) _status.Text = NoticeContentFactory.StatusText(ex); }
    }

    private async Task SemanticSearchAsync()
    {
        if (string.IsNullOrWhiteSpace(_search.Text)) { _status.Text = "请先输入语义搜索词。"; return; }
        var version = ++_loadVersion;
        try
        {
            var records = await _api.GetMemoriesAsync(_character.Id, _search.Text);
            if (version != _loadVersion) return;
            _inUse.ItemsSource = records.Select(Item).ToArray(); _orphaned.ItemsSource = Array.Empty<ListBoxItem>();
            _next.IsEnabled = false; _status.Text = $"语义搜索 {records.Count} 条结果；此搜索可能调用远端向量。读取第一页可返回带来源的本地资料。";
        }
        catch (Exception ex) { if (version == _loadVersion) _status.Text = NoticeContentFactory.StatusText(ex); }
    }

    private void NewRecord()
    {
        _selected = null; _selectedOrphan = null;
        _inUse.SelectedItem = null; _orphaned.SelectedItem = null;
        _kind.Text = "fact"; _summary.Text = ""; _tags.Text = ""; _importance.Value = 0.5;
        _provenance.Text = "手动新建的用户事实";
        SetEditable(true); _keep.IsEnabled = false; _save.IsEnabled = true; _summary.Focus();
    }

    private void SelectInUse(ListBoxItem? item)
    {
        if (item?.Tag is MemoryDetailsResponse detail)
        {
            _orphaned.SelectedItem = null; _selectedOrphan = null;
            _selected = new MemoryRecord(detail.Id, detail.CharacterId, detail.Kind, detail.Content, detail.Tags, detail.Importance, null, DateTimeOffset.UnixEpoch);
            _kind.Text = detail.Kind; _summary.Text = detail.Content; _tags.Text = detail.Tags; _importance.Value = detail.Importance;
            ShowProvenance(detail); SetEditable(detail.Status == "active"); _keep.IsEnabled = false; _save.IsEnabled = detail.Status == "active";
            return;
        }
        if (item?.Tag is not MemoryRecord record) return;
        _orphaned.SelectedItem = null;
        _selected = record; _selectedOrphan = null;
        _kind.Text = record.Kind; _summary.Text = record.Summary; _tags.Text = record.Tags; _importance.Value = record.Importance;
        SetEditable(true); _keep.IsEnabled = false; _save.IsEnabled = true;
        _provenance.Text = _narrator ? "语义搜索结果；返回关键词浏览可查看详细来源。" : "";
    }

    private void SelectOrphan(ListBoxItem? item)
    {
        if (item?.Tag is not MemoryDetailsResponse detail) return;
        _inUse.SelectedItem = null;
        _selected = null; _selectedOrphan = detail;
        // 孤立的记忆没有可编辑的正文来源，只承认它或删掉它；把编辑框锁住，避免"改内容"被当成第二条恢复通道。
        _kind.Text = detail.Kind; _summary.Text = detail.Content; _tags.Text = detail.Tags; _importance.Value = detail.Importance;
        ShowProvenance(detail);
        SetEditable(false); _keep.IsEnabled = true; _save.IsEnabled = false;
        _status.Text = "这条事实的依据已被删掉，确认保留会重新启用它，但不重建依据。";
    }

    private void ShowProvenance(MemoryDetailsResponse detail)
    {
        _provenance.Text = $"用户事实 · {NarrativeContinuityText.Origin(detail.Origin)} · {NarrativeContinuityText.Status(detail.Status)} · 版本 {detail.Revision}" +
            (detail.Status == "orphaned" ? "\n依据已删除；确认保留不会恢复已删证据。" :
            string.Join("", detail.Evidence.Take(40).Select(x => $"\n依据：会话 {x.ConversationId} · 消息 #{x.MessageId} · {x.Excerpt}")));
    }

    private void SetEditable(bool value) { foreach (var c in new Control[] { _kind, _summary, _tags, _importance }) c.IsEnabled = value; }

    private async Task SaveAsync()
    {
        if (_selectedOrphan is not null) return; // 孤立的记忆走"确认保留"，不走编辑保存。
        var kind = _kind.Text?.Trim(); var summary = _summary.Text?.Trim();
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(summary)) { _status.Text = "类型和内容不能为空"; return; }
        try
        {
            if (_selected is null) await _api.CreateMemoryAsync(new CreateMemoryRequest(_character.Id, kind, summary, _tags.Text?.Trim() ?? "", _importance.Value));
            else await _api.UpdateMemoryAsync(_selected.Id, _character.Id, new UpdateMemoryRequest(kind, summary, _tags.Text?.Trim() ?? "", _importance.Value));
            NewRecord(); await ReloadAsync(_search.Text); _status.Text = "已保存";
        }
        catch (Exception ex) { _status.Text = $"保存失败：{ex.Message}"; }
    }

    // 确认保留＝一次状态迁移（orphaned→active），不是"反删除"；不重建证据，撞同指纹会被服务端拒。
    private async Task KeepAsync()
    {
        if (_selectedOrphan is not { } orphan) { _status.Text = "请先选择一条被删掉依据的记忆"; return; }
        try
        {
            await _api.ConfirmKeepMemoryAsync(orphan.Id, _character.Id);
            _selectedOrphan = null; await ReloadAsync(_search.Text); _status.Text = "已确认保留，她会重新把这件事当回事";
        }
        catch (Exception ex) { _status.Text = $"确认保留失败：{ex.Message}"; }
    }

    private async Task DeleteAsync()
    {
        var id = _selected?.Id ?? _selectedOrphan?.Id;
        if (id is not long target) { _status.Text = "请先选择一条记忆"; return; }
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) { _status.Text = "无法弹出确认，删除已取消"; return; }
        // 删除是永久动作（D1 写墓碑，此后自动学不回来），先问一句，文案说清"不会再重新学到"这一层。
        var actions = new[]
        {
            new MessengerDialogAction("cancel", "取消"),
            new MessengerDialogAction(ConfirmDeleteId, "永久删除", Destructive: true)
        };
        var result = await PryMessengerConfirmDialog.ShowAsync(owner, "删除长期记忆", "确定永久删除这条记忆吗？",
            "删掉之后她不会再重新学到这句话，除非你亲手再录入一次。此操作不可撤销。", actions, "#5B8CFF");
        if (result != ConfirmDeleteId) return;
        try { await _api.DeleteMemoryAsync(target, _character.Id); NewRecord(); await ReloadAsync(_search.Text); _status.Text = "已删除"; }
        catch (Exception ex) { _status.Text = $"删除失败：{ex.Message}"; }
    }
}
