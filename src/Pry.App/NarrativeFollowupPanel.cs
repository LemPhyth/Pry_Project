using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App;

internal sealed class NarrativeFollowupPanel : UserControl
{
    private readonly PryBackendClient _api;
    private readonly string _room;
    private readonly StackPanel _items = new() { Spacing = 10 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted") };
    private readonly Button _refresh = new() { Content = "刷新计划" };
    public event Action? OpenContactSettings;

    public NarrativeFollowupPanel(PryBackendClient api, string room)
    {
        _api = api; _room = room;
        var settings = new Button { Content = "主动话题设置", Classes = { "primary" }, CornerRadius = new CornerRadius(15) };
        settings.Click += (_, _) => OpenContactSettings?.Invoke();
        _refresh.Click += async (_, _) => await LoadAsync();
        var headerCard = PryUi.Section(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                PryUi.Heading("本房间待续聊计划"),
                PryUi.Hint("到期只会评估是否继续联系，不保证发送。仍遵守主动联系开关、安静时段与使用状态；最多保留至登记到期后的 24 小时。"),
                PryUi.Actions(_refresh, settings),
                _status
            }
        });
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(26, 20, 26, 28), Spacing = 16, MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Stretch,
                Children = { headerCard, _items }
            }
        };
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    private async Task<bool> LoadAsync()
    {
        _refresh.IsEnabled = false;
        try
        {
            var plans = (await _api.GetNarrativeIntentsAsync(_room)).Where(NarrativeFollowupText.IsPending).OrderBy(x => x.DueAtUtc).ToArray();
            _items.Children.Clear();
            foreach (var plan in plans) _items.Children.Add(Row(plan));
            _status.Text = plans.Length == 0 ? "本房间没有待评估或处理中的续聊计划。" : $"本房间有 {plans.Length} 条待评估或处理中的计划。";
            return true;
        }
        catch (Exception ex) { _status.Text = NoticeContentFactory.StatusText(ex); return false; }
        finally { _refresh.IsEnabled = true; }
    }

    private Control Row(NarrativeIntentResponse plan)
    {
        var cancel = new Button { Content = "取消计划", Classes = { "danger" }, HorizontalAlignment = HorizontalAlignment.Left };
        cancel.Click += async (_, _) =>
        {
            cancel.IsEnabled = false;
            await CancelAsync(plan);
            cancel.IsEnabled = true;
        };
        return PryUi.Section(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = plan.Topic, FontSize = 14, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap, MaxHeight = 64, ClipToBounds = true },
                PryUi.Hint($"{NarrativeFollowupText.Source(plan)} · {plan.DueAtUtc.LocalDateTime:MM-dd HH:mm} 起评估 · {plan.ExpiresAtUtc.LocalDateTime:MM-dd HH:mm} 到期"),
                PryUi.Hint(NarrativeFollowupText.State(plan)),
                cancel
            }
        });
    }

    private async Task CancelAsync(NarrativeIntentResponse plan)
    {
        try
        {
            await _api.CancelNarrativeIntentAsync(_room, plan.Id);
            var refreshed = await LoadAsync();
            _status.Text = refreshed ? "取消请求已处理；列表显示当前仍待处理的计划。" : "取消请求已处理，列表刷新失败，请刷新确认最新状态。";
        }
        catch (Exception ex) { _status.Text = NoticeContentFactory.StatusText(ex); }
    }
}
