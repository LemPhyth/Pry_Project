using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App;

/// <summary>Existing settings surface, with independently saved model-wide API permission.</summary>
internal sealed class ApiCallSettingsPanel : UserControl
{
    private readonly PryBackendClient _api;
    private ApiCallPolicyResponse? _policy;
    private string? _modelId;
    private string? _requestedModelId;
    private bool _busy, _mustReload;
    private long _loadRevision;
    private readonly TextBlock _model = Text("正在读取当前文字模型…"), _period = Text(""), _summary = Text(""), _status = Text("");
    private readonly ComboBox _models = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _allow = new() { Content = "允许此模型在后台调用 API（可能计费）", IsEnabled = false };
    private readonly NumericUpDown _limit = new() { Minimum = 1, Maximum = 1000, Increment = 1, FormatString = "0", IsEnabled = false };
    private readonly Button _reload = new() { Content = "重新读取许可与用量" }, _save = new() { Content = "仅保存后台 API 许可与上限", IsEnabled = false };
    private readonly StackPanel _recent = new() { Spacing = 8 };
    private readonly Border _error = new() { IsVisible = false };

    public ApiCallSettingsPanel(PryBackendClient api)
    {
        _api = api;
        _save.Classes.Add("primary");
        _save.CornerRadius = new CornerRadius(15);
        _models.SelectionChanged += async (_, _) =>
        {
            if (!_busy && _models.SelectedItem is ComboBoxItem { Tag: ModelProfileResponse model }) await SelectModelAsync(model.Id);
        };
        _reload.Click += async (_, _) => await LoadAsync();
        _save.Click += async (_, _) => await SaveAsync();
        var usageBox = PryUi.InsetCard(new StackPanel { Spacing = 6, Children = { _model, _period, _summary } });
        Content = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                PryUi.Heading("后台 API 许可与调用记录"),
                PryUi.Hint("此许可控制后台主动评估与独立生活调用，与向本房间主动发送消息的许可分别保存；已手动启用的记忆向量检索不受后台主动次数限制。"),
                PryUi.Field("查看模型许可（不会切换运行模型）", _models),
                usageBox,
                _allow,
                PryUi.Field("每日后台 API 尝试上限（1–1000）", _limit),
                new Expander { Header = "近期调用（最多 20 项，可能跨日；不是本日全量）", Content = PryUi.InsetCard(_recent) },
                _status,
                _error,
                PryUi.Actions(_reload, _save)
            }
        };
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    private static TextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 19, Foreground = PryVisualTheme.Get("Muted") };

    private async Task LoadAsync()
    {
        if (_busy) return;
        var revision = ++_loadRevision;
        _busy = true; _error.IsVisible = false; _policy = null; _modelId = null;
        _allow.IsChecked = false; _limit.Value = 50;
        _model.Text = "正在读取当前文字模型与许可…"; _status.Text = "";
        _period.Text = ""; _summary.Text = ""; _recent.Children.Clear(); Controls();
        try
        {
            var models = await _api.GetModelsAsync();
            if (revision != _loadRevision) return;
            var model = models.FirstOrDefault(m => m.Id == _requestedModelId) ?? models.FirstOrDefault(m => m.SelectedForText)
                ?? models.FirstOrDefault(m => m.SelectedForEmbedding) ?? models.FirstOrDefault();
            var choices = models.Select(m => new ComboBoxItem
            {
                Tag = m,
                Content = $"{m.DisplayName} · {m.Provider}" + (m.SelectedForText ? " · 当前文字" : "") + (m.SelectedForEmbedding ? " · 当前向量" : "")
            }).ToArray();
            _models.ItemsSource = choices; _models.SelectedItem = choices.FirstOrDefault(c => ((ModelProfileResponse)c.Tag!).Id == model?.Id);
            _policy = null; _modelId = model?.Id; _recent.Children.Clear(); _period.Text = ""; _summary.Text = "";
            if (model is null)
            {
                _model.Text = "尚未选择文字模型，请先在模型设置中选择。";
                _status.Text = "未读取到 API 许可或用量，不按零消耗显示。";
                return;
            }
            _model.Text = $"正在查看：{model.DisplayName} · Provider：{model.Provider} · 模型：{model.ModelName}\n模型配置 ID：{model.Id} · 上下文 {model.ContextSize} token · 单次输出上限 {model.MaxOutputTokens} token";
            if (model.Provider == "local-llama")
            {
                _status.Text = "当前是本地推理模型，此 API 许可不适用；主动联系策略仍独立生效。";
                return;
            }
            await RefreshUsageAsync(model.Id, revision);
            _mustReload = false;
            _status.Text = "已读取许可与用量。此页面只查询本地宿主，不会发起模型调用。";
        }
        catch (Exception ex) { _policy = null; _status.Text = "许可或用量未能读取，不能按零消耗判断。"; ShowError(ex); }
        finally { _busy = false; Controls(); }
    }

    private async Task SelectModelAsync(string modelId)
    {
        if (_busy) return;
        _requestedModelId = modelId;
        await LoadAsync();
    }

    private async Task RefreshUsageAsync(string modelId, long revision)
    {
        var usage = await _api.GetApiUsageAsync(modelId);
        if (revision != _loadRevision) return;
        if (usage.ModelId != modelId || usage.Policy is null || usage.Policy.ModelId != modelId || usage.RecentCalls is null ||
            usage.ResetsAtUtc <= usage.PeriodStartUtc || usage.Policy.DailyBackgroundLimit is < 1 or > 1000 ||
            usage.BackgroundCalls < 0 || usage.BackgroundRemaining < 0 || usage.ForegroundCalls < 0 || usage.UnknownUsageCalls < 0)
            throw new InvalidDataException("API 用量回执不完整或属于其他模型，未确认当前许可和用量。");
        _policy = usage.Policy;
        _allow.IsChecked = usage.Policy.AllowBackgroundCalls; _limit.Value = usage.Policy.DailyBackgroundLimit;
        _period.Text = ApiUsageText.Period(usage); _summary.Text = ApiUsageText.Summary(usage);
        _recent.Children.Clear();
        foreach (var call in usage.RecentCalls.Take(20)) _recent.Children.Add(Text(ApiUsageText.Call(call)));
        if (_recent.Children.Count == 0) _recent.Children.Add(Text("服务未返回近期调用记录。"));
    }

    private async Task SaveAsync()
    {
        if (_busy || _mustReload || _policy is null || _modelId is null) return;
        if (_limit.Value is not { } limit || limit < 1 || limit > 1000 || decimal.Truncate(limit) != limit)
        { _status.Text = "后台 API 每日上限必须是 1–1000 的整数。"; return; }
        var modelId = _modelId; var revision = _loadRevision;
        var request = new SaveApiCallPolicyRequest(_policy.Revision, _allow.IsChecked == true, (int)limit);
        _busy = true; _error.IsVisible = false; Controls();
        var saved = false;
        try
        {
            var result = await _api.SaveApiCallPolicyAsync(modelId, request);
            if (result.ModelId != modelId || result.AllowBackgroundCalls != request.AllowBackgroundCalls || result.DailyBackgroundLimit != request.DailyBackgroundLimit)
                throw new InvalidDataException("许可保存回执与本次请求不一致，请重新读取确认。");
            _policy = result; saved = true;
            await RefreshUsageAsync(modelId, revision);
            _status.Text = "后台 API 许可与上限已保存，主动联系策略未被修改。关闭许可后不再允许新的后台请求；上游已受理的调用可能仍有消耗。";
        }
        catch (Exception ex)
        {
            var conflict = ex is PryBackendException { StatusCode: System.Net.HttpStatusCode.Conflict };
            if (conflict) _mustReload = true;
            _status.Text = saved ? "后台 API 许可已保存，但用量刷新失败；可稍后重新读取。"
                : conflict
                    ? "后台 API 设置已被其他窗口更新，请先重新读取许可后再修改。"
                    : "本次保存失败，可调整后再次点击保存或重新读取核对。";
            if (saved) { _summary.Text = "当前用量尚未确认。"; _recent.Children.Clear(); }
            ShowError(ex);
        }
        finally { _busy = false; Controls(); }
    }

    private void Controls()
    {
        _reload.IsEnabled = !_busy;
        _models.IsEnabled = !_busy;
        _save.IsEnabled = _allow.IsEnabled = _limit.IsEnabled = !_busy && !_mustReload && _policy is not null;
    }
    private void ShowError(Exception ex) { _error.Child = NoticeContentFactory.Create(ex).Content; _error.IsVisible = true; }
}
