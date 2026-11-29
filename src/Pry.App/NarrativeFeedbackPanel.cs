using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Pry.App.Services;
using Pry.Contracts;

namespace Pry.App;

internal sealed class NarrativeFeedbackPanel : UserControl
{
    private readonly NarrativeFeedbackActions _actions;
    private readonly string _room;
    private readonly long _message;
    private readonly bool _allowNew;
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13.5, LineHeight = 20 },
        _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted") };
    private readonly Border _error = new() { IsVisible = false };
    private readonly Button _approve = new() { Content = "就是这样（认可表达）", IsEnabled = false },
        _reject = new() { Content = "别这样说（反对表达）", IsEnabled = false },
        _revoke = new() { Content = "撤回已有表达反馈", IsEnabled = false };

    public NarrativeFeedbackPanel(NarrativeFeedbackActions actions, string room, long message, bool allowNew)
    {
        _actions = actions; _room = room; _message = message; _allowNew = allowNew;
        _approve.Classes.Add("primary");
        _reject.Classes.Add("danger");
        var refresh = new Button { Content = "读取当前反馈", HorizontalAlignment = HorizontalAlignment.Left };
        refresh.Click += async (_, _) => await LoadAsync();
        _approve.Click += async (_, _) => await ApplyAsync(NarrativeFeedbackAction.Approve);
        _reject.Click += async (_, _) => await ApplyAsync(NarrativeFeedbackAction.Reject);
        _revoke.Click += async (_, _) => await ApplyAsync(NarrativeFeedbackAction.Revoke);
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 16, Margin = new Thickness(26, 20, 26, 28), MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Stretch,
                Children =
                {
                    PryUi.Section(new StackPanel
                    {
                        Spacing = 14,
                        Children =
                        {
                            PryUi.Heading($"消息 #{message} 的表达反馈"),
                            PryUi.Hint("表达反馈只代表你对说话方式的态度，不确认事实或约定。资格以服务端的真实投递和来源状态为准；查看不会调用模型。"),
                            refresh,
                            PryUi.InsetCard(_state),
                            PryUi.Actions(_approve, _reject, _revoke),
                            _status,
                            _error
                        }
                    })
                }
            }
        };
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    private void Render(NarrativeFeedbackStateResponse? state)
    {
        _approve.IsEnabled = _reject.IsEnabled = _allowNew && state?.Eligible == true;
        _revoke.IsEnabled = state?.State is "approved" or "rejected";
        _state.Text = state is null ? "反馈状态未确认" : $"{NarrativeContinuityText.Feedback(state.State)} · 版本 {state.Revision}\n" +
            (state.Eligible ? "服务端确认此消息可反馈。" : NarrativeContinuityText.Reason(state.Reason));
    }
    private async Task LoadAsync()
    {
        Render(null);
        try { Render(await _actions.ReadAsync(_room, _message)); _error.IsVisible = false; _status.Text = "已读取当前反馈。"; }
        catch (Exception ex) { _status.Text = "当前反馈读取失败，请查看详情。"; ShowError(ex); }
    }
    private async Task ApplyAsync(NarrativeFeedbackAction action)
    {
        Render(null);
        var result = await _actions.ApplyAsync(_room, _message, action, _allowNew);
        Render(result.State); _status.Text = result.Status;
        if (result.Error is { } ex) ShowError(ex); else _error.IsVisible = false;
    }
    private void ShowError(Exception ex) { _error.Child = NoticeContentFactory.Create(ex).Content; _error.IsVisible = true; }
}
