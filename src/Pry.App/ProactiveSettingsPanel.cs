using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Pry.Client;
using Pry.Contracts;
using Pry.App.Services;

namespace Pry.App;

internal sealed class ProactiveSettingsPanel : UserControl
{
    private readonly PryBackendClient _api;
    private readonly string _character, _room;
    private ProactivePolicyResponse? _policy;
    private readonly CheckBox _enabled = new() { Content = "允许角色在空闲时主动找我聊天" };
    private readonly CheckBox _quiet = new() { Content = "启用安静时段" };
    private readonly NumericUpDown _idle = new(), _interval = new(), _limit = new();
    private readonly TextBox _zone = new(), _start = new(), _end = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _error = new() { IsVisible = false };
    public ProactiveSettingsPanel(PryBackendClient api, string character, string room, bool narrator = false)
    {
        _api = api; _character = character; _room = room;
        var form = new StackPanel { Spacing = 24, Margin = new Thickness(24), MaxWidth = 800 };
        var contact = new StackPanel { Spacing = 16, Children = {
            PryUi.Heading("联系节奏"), PryUi.Hint(narrator
                ? "设置应用于当前角色及会话。它允许已登记的稍后续聊在到期后评估；仍须你空闲、模型已加载且不在安静时段，不保证发送。"
                : "设置应用于当前角色及会话。角色会在你空闲时，使用已加载的聊天模型发起话题。"),
            _enabled, PryUi.Field("空闲多久后可以联系（秒）", _idle),
            PryUi.Field("两次尝试的最短间隔（秒）", _interval), PryUi.Field(narrator ? "每日叙事评估尝试上限" : "每日最多消息数", _limit) } };
        var quiet = new StackPanel { Spacing = 16, Children = { PryUi.Heading("安静时段"), _quiet, PryUi.Field("时区", _zone) } };
        var times = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 16 };
        times.Children.Add(PryUi.Field("开始（HH:mm）", _start));
        var end = PryUi.Field("结束（HH:mm）", _end); Grid.SetColumn(end, 1); times.Children.Add(end);
        quiet.Children.Add(times);
        form.Children.Add(PryUi.Section(contact)); form.Children.Add(PryUi.Section(quiet));
        if (narrator)
        {
            form.Children.Add(PryUi.Section(new NarrativeLifeSettingsPanel(api, character)));
            form.Children.Add(PryUi.Hint("后台 API 许可与新用量控制仅适用于新叙事实验（Narrator）。"));
            form.Children.Add(PryUi.Section(new ApiCallSettingsPanel(api)));
        }
        else form.Children.Add(PryUi.Hint("后台 API 许可与新用量控制仅适用于新叙事实验（Narrator）；当前旧回复链继续沿用原策略。"));
        var save = new Button { Content = "保存主动话题设置", Classes = { "primary" } };
        var reload = new Button { Content = "重新读取策略与状态" };
        reload.Click += async (_, _) => await LoadAsync();
        save.Click += async (_, _) =>
        {
            if (_policy is null) return;
            if (!TimeOnly.TryParseExact(_start.Text, "HH:mm", out var start) || !TimeOnly.TryParseExact(_end.Text, "HH:mm", out var end))
            { _status.Text = "请使用 HH:mm 输入安静时段"; return; }
            save.IsEnabled = false;
            _error.IsVisible = false;
            try
            {
                _policy = await _api.SaveProactivePolicyAsync(_character, new SaveProactivePolicyRequest(_policy.Revision, _room,
                    _enabled.IsChecked == true, (int)(_idle.Value ?? 0), (int)(_interval.Value ?? 0), (int)(_limit.Value ?? 0),
                    _zone.Text ?? "", start.Hour * 60 + start.Minute, end.Hour * 60 + end.Minute, _quiet.IsChecked == true));
                _status.Text = "主动话题设置已保存";
            }
            catch (Exception ex) { _status.Text = "主动联系设置未确认；请重新读取后核对，未修改后台 API 许可。"; ShowError(ex); }
            finally { save.IsEnabled = true; }
        };
        _status.Foreground = PryVisualTheme.Get("Muted"); _status.FontSize = 13;
        var actions = PryUi.Actions(reload, save); actions.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = PryUi.Footer(new StackPanel { Spacing = 8, Children = { _status, _error, actions } });
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { new ScrollViewer { Content = form }, footer } };
        Grid.SetRow(footer, 1); Content = root;
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }
    private async Task LoadAsync()
    {
        try
        {
            _error.IsVisible = false;
            _policy = await _api.GetProactivePolicyAsync(_character);
            _enabled.IsChecked = _policy.Enabled; _enabled.IsEnabled = _policy.DeliveryAvailable;
            _idle.Value = _policy.IdleSeconds; _interval.Value = _policy.MinimumIntervalSeconds; _limit.Value = _policy.DailyLimit;
            _quiet.IsChecked = _policy.QuietHoursEnabled; _zone.Text = _policy.TimeZoneId;
            _start.Text = $"{_policy.QuietStartMinute / 60:00}:{_policy.QuietStartMinute % 60:00}";
            _end.Text = $"{_policy.QuietEndMinute / 60:00}:{_policy.QuietEndMinute % 60:00}";
            var state = await _api.GetProactiveStatusAsync(_character);
            _status.Text = $"今日已发送 {state.SentToday} 条。" + (state.State switch
            {
                "disabled" => "主动话题未开启", "model_not_loaded" => "请先正常聊天以加载模型", "generating" => "角色正在评估是否联系",
                "no_due_intent" => "本房间没有待续聊计划，可从用户消息菜单登记", "intent_scheduled" => "已登记续聊计划，等待到期评估，不保证发送",
                "awaiting_user_reply" => "等待你回复后再联系", "quiet_hours" => "现在处于安静时段",
                "activity_stale" => "等待应用同步活动状态", "user_busy" => "正在等待你空闲", "daily_limit" => "今日已达到上限",
                "target_unavailable" => "目标会话不可用", "minimum_interval" => "等待联系间隔", "idle_threshold" => "等待空闲时长",
                "api_background_disabled" => "后台 API 调用未获许可，请检查下方独立开关",
                "api_background_limit" => "本模型今日后台 API 次数已达上限，请查看下方用量",
                "api_call_permission_changed" => "后台 API 许可已变化，旧评估不再具有资格",
                "eligible" => "条件满足，等待调度", _ => "等待状态更新"
            });
        }
        catch (Exception ex) { _status.Text = "主动联系策略或状态未能读取，请查看详情。"; ShowError(ex); }
    }
    private void ShowError(Exception ex) { _error.Child = NoticeContentFactory.Create(ex).Content; _error.IsVisible = true; }
}
