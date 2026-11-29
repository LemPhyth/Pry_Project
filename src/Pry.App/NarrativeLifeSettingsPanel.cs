using Avalonia;
using Avalonia.Controls;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App;

internal sealed class NarrativeLifeSettingsPanel : UserControl
{
    private readonly PryBackendClient _api;
    private readonly string _character;
    private NarrativeLifePolicyResponse? _policy;
    private SaveNarrativeLifePolicyRequest? _pendingSave;
    private readonly CheckBox _enabled = new() { Content = "允许角色独立生活（默认关闭）" };
    private readonly NumericUpDown _interval = new() { Minimum = 60, Maximum = 604800, Value = 7200, Increment = 60 };
    private readonly TextBlock _status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12.5, LineHeight = 19, Foreground = PryVisualTheme.Get("Muted") };
    private readonly Border _error = new() { IsVisible = false };
    private readonly Button _save = new() { Content = "仅保存独立生活设置" };

    public NarrativeLifeSettingsPanel(PryBackendClient api, string character)
    {
        _api = api; _character = character;
        _save.Classes.Add("primary");
        _save.CornerRadius = new CornerRadius(15);
        var refresh = new Button { Content = "读取生活状态" };
        refresh.Click += async (_, _) => await LoadAsync();
        _save.Click += async (_, _) => await SaveAsync();
        Content = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                PryUi.Heading("角色独立生活"),
                PryUi.Hint("近况推进可以只更新角色世界，不发送消息。此开关不会开启主动联系或后台 API；使用远端模型仍须独立许可与额度。"),
                _enabled,
                PryUi.Field("场景评估间隔（秒，60 至 604800）", _interval),
                PryUi.Actions(refresh, _save),
                PryUi.InsetCard(_status),
                _error
            }
        };
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        _save.IsEnabled = false;
        try
        {
            var snapshot = await _api.GetNarrativeContinuityAsync(_character);
            if (snapshot.CharacterId != _character) throw new InvalidDataException("生活状态回执的角色不一致。");
            _policy = snapshot.LifePolicy; _enabled.IsChecked = _policy.Enabled; _interval.Value = _policy.SceneIntervalSeconds;
            if (_pendingSave is { } pending && _policy.Revision > pending.ExpectedRevision) _pendingSave = null;
            var status = snapshot.LifeStatus;
            _status.Text = (_policy.Enabled ? "独立生活已开启。" : "独立生活未开启。") + NarrativeContinuityText.Reason(status.Reason) +
                (status.LastAdvancedAtUtc is { } last ? $"\n上次近况推进：{last.ToLocalTime():MM-dd HH:mm:ss}" : "\n尚无近况推进记录") +
                (status.NextEvaluationAtUtc is { } next ? $" · 下次可评估：{next.ToLocalTime():MM-dd HH:mm:ss}" : "") + $"\n待处理意图：{status.PendingIntents}。评估不保证联系。";
            _error.IsVisible = false;
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _save.IsEnabled = _policy is not null; }
    }

    private async Task SaveAsync()
    {
        if (_policy is null) return;
        _save.IsEnabled = false;
        try
        {
            var enabled = _enabled.IsChecked == true; var seconds = (int)(_interval.Value ?? 7200);
            if (_pendingSave is not { } pending || pending.ExpectedRevision != _policy.Revision || pending.Enabled != enabled || pending.SceneIntervalSeconds != seconds)
                _pendingSave = new SaveNarrativeLifePolicyRequest(_policy.Revision, enabled, seconds, Guid.NewGuid().ToString("N"));
            _policy = await _api.SaveNarrativeLifePolicyAsync(_character, _pendingSave);
            _pendingSave = null;
            _status.Text = "独立生活设置已保存；主动联系与后台 API 许可未联动。"; _error.IsVisible = false;
        }
        catch (Exception ex)
        {
            var conflict = ex is PryBackendException { StatusCode: System.Net.HttpStatusCode.Conflict };
            if (conflict) _policy = null;
            _status.Text = conflict
                ? "设置已被其他操作更新；编辑内容保留，请先重新读取后核对。"
                : "保存失败；编辑内容保留，可再次点击保存或重新读取核对。";
            ShowError(ex);
        }
        finally { _save.IsEnabled = _policy is not null; }
    }
    private void ShowError(Exception ex) { _error.Child = NoticeContentFactory.Create(ex).Content; _error.IsVisible = true; }
}
