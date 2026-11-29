using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App;

internal sealed class NarrativeCognitionPanel : UserControl
{
    private static readonly string[] Kinds = ["", "UserReportedFact", "CharacterFiction", "CharacterBelief", "Proposal", "ConfirmedAgreement"];
    private readonly PryBackendClient _api;
    private readonly string _character;
    private readonly ComboBox _kind = new() { ItemsSource = Kinds.Select(x => x == "" ? "全部类型" : NarrativeContinuityText.Kind(x)).ToArray(), SelectedIndex = 0 };
    private readonly StackPanel _items = new() { Spacing = 10 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted") };
    private readonly Border _error = new() { IsVisible = false };
    private readonly Button _next = new() { Content = "下一页（最多 40 条）", IsEnabled = false };
    private string? _cursor;
    private int _loadVersion;
    private readonly Dictionary<string, string> _keys = [];

    public NarrativeCognitionPanel(PryBackendClient api, string character)
    {
        _api = api; _character = character;
        var refresh = new Button { Content = "读取第一页" };
        refresh.Click += async (_, _) => await LoadAsync();
        _next.Click += async (_, _) => await LoadAsync(_cursor);
        _kind.SelectionChanged += async (_, _) => await LoadAsync();
        var headerCard = PryUi.Section(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                PryUi.Heading("角色资料与约定"),
                PryUi.Hint("角色虚构经历与信念不代表用户事实。提议只有在你点“我确认此约定”后才成为显式确认；认可表达不等于确认约定。浏览和筛选只读数据库，不调用模型。"),
                _kind,
                PryUi.Actions(refresh, _next),
                _status,
                _error
            }
        });
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 14, Margin = new Thickness(24, 18, 24, 28), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Stretch,
                Children = { headerCard, _items }
            }
        };
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    private async Task<bool> LoadAsync(string? cursor = null)
    {
        var version = ++_loadVersion;
        _next.IsEnabled = false;
        try
        {
            var page = await _api.GetNarrativeCognitionsAsync(_character, Kinds[Math.Clamp(_kind.SelectedIndex, 0, Kinds.Length - 1)], cursor);
            if (version != _loadVersion) return false;
            _cursor = page.NextCursor; _items.Children.Clear();
            foreach (var item in page.Items.Take(40)) _items.Children.Add(Row(item));
            _next.IsEnabled = _cursor is not null; _error.IsVisible = false;
            _status.Text = $"本页 {page.Items.Count} 条资料。" + (_cursor is not null ? "还有下一页。" : "已到末页。");
            return true;
        }
        catch (Exception ex) { if (version == _loadVersion) ShowError(ex, "资料读取失败，显示内容可能已过期。"); return false; }
    }

    private Control Row(NarrativeCognitionResponse item)
    {
        var body = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = item.Text, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 21 },
                PryUi.Hint($"{NarrativeContinuityText.Kind(item.Kind)} · {NarrativeContinuityText.Origin(item.Origin)} · {NarrativeContinuityText.Status(item.Status)} · 版本 {item.Revision}\n{NarrativeContinuityText.Source(item.Source)}")
            }
        };
        if (item.Status != "forgotten")
        {
            var forget = new Button { Content = "遗忘此资料", Classes = { "danger" }, HorizontalAlignment = HorizontalAlignment.Left };
            forget.Click += async (_, _) => { forget.IsEnabled = false; try { await MutateAsync(item, false); } finally { forget.IsEnabled = true; } };
            body.Children.Add(forget);
            if (item.Kind == "Proposal" && item.Status == "active" && item.Source.Valid)
            {
                var confirm = new Button { Content = "我确认此约定", Classes = { "primary" }, CornerRadius = new CornerRadius(15), HorizontalAlignment = HorizontalAlignment.Left };
                confirm.Click += async (_, _) => { confirm.IsEnabled = false; try { await MutateAsync(item, true); } finally { confirm.IsEnabled = true; } };
                body.Children.Add(confirm);
            }
        }
        return PryUi.Section(body);
    }

    private async Task MutateAsync(NarrativeCognitionResponse item, bool confirm)
    {
        var operation = $"{item.Id}/{item.Revision}/{confirm}";
        if (!_keys.TryGetValue(operation, out var key)) _keys[operation] = key = Guid.NewGuid().ToString("N");
        try
        {
            var request = new MutateNarrativeCognitionRequest(item.Revision, key);
            var result = confirm ? await _api.ConfirmNarrativeCognitionAsync(_character, item.Id, request) : await _api.ForgetNarrativeCognitionAsync(_character, item.Id, request);
            var refreshed = await LoadAsync(); _status.Text = NarrativeContinuityText.Mutation(result) + (refreshed ? "。" : "；刷新失败，请重新读取。");
        }
        catch (Exception ex) { ShowError(ex, "操作未确认或资料已变化，请先重新读取核对；不会自动重试。"); }
    }
    private void ShowError(Exception ex, string text) { _status.Text = text; _error.Child = NoticeContentFactory.Create(ex).Content; _error.IsVisible = true; }
}
