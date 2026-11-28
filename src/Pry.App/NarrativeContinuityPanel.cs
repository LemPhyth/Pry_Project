using Avalonia.Controls;
using Avalonia.Media;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App;

internal sealed class NarrativeContinuityPanel : UserControl
{
    private readonly PryBackendClient _api;
    private readonly string _character;
    private NarrativeContinuityResponse? _snapshot;
    private readonly StackPanel _current = new() { Spacing = 8 }, _overlays = new() { Spacing = 10 }, _history = new() { Spacing = 8 };
    private readonly ComboBox _domain = new() { ItemsSource = new[] { "场景", "心情", "当前动机" }, SelectedIndex = 0 };
    private readonly TextBox _draft = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxLength = 320 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _error = new() { IsVisible = false };
    private readonly Button _save = new() { Content = "保存此项近况" };
    private readonly Dictionary<string, string> _keys = [];
    public NarrativeContinuityPanel(PryBackendClient api, string character)
    {
        _api = api; _character = character;
        var refresh = new Button { Content = "读取最新近况与来源" };
        refresh.Click += async (_, _) => await LoadAsync();
        _domain.SelectionChanged += (_, _) => FillDraft();
        _save.Click += async (_, _) => await SaveAsync();
        Content = new StackPanel { Spacing = 14, Children = { PryUi.Heading("角色当前近况（新叙事）"),
            PryUi.Hint("作者设定与运行中变化分开保存。这里只展示陈述性资料；关系变化只显示描述。刷新不会覆盖正在编辑的内容。"), refresh,
            _current, PryUi.Field("人工修订近况（最多 320 字；动机可清空表示结束）", _domain), _draft, _save, _status, _error,
            PryUi.Heading("近期变化与撤销"), _overlays, PryUi.Heading("表达反馈经验与继承说明（各最多 40 条）"), _history } };
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }
    private string Domain => new[] { "scene", "mood", "motive" }[Math.Clamp(_domain.SelectedIndex, 0, 2)];
    private void FillDraft()
    {
        if (_snapshot is null) return;
        _draft.Text = Domain switch { "scene" => _snapshot.Scene, "mood" => _snapshot.Mood, _ => _snapshot.Motive };
    }
    private async Task<bool> LoadAsync()
    {
        try
        {
            var first = _snapshot is null;
            var received = await _api.GetNarrativeContinuityAsync(_character);
            if (received.CharacterId != _character) throw new InvalidDataException("近况回执的角色不一致。");
            _snapshot = received;
            _current.Children.Clear(); _overlays.Children.Clear(); _history.Children.Clear();
            _current.Children.Add(PryUi.Hint($"作者设定版本 {_snapshot.CanonRevision} · 近况版本 {_snapshot.StateRevision}"));
            foreach (var (name, text) in new[] { ("场景", _snapshot.Scene), ("心情", _snapshot.Mood), ("当前动机", _snapshot.Motive) })
                _current.Children.Add(Line($"{name}：{(string.IsNullOrWhiteSpace(text) ? "尚无记录" : text)}"));
            foreach (var overlay in _snapshot.Overlays.Take(40))
            {
                var row = new StackPanel { Spacing = 6, Children = { Line($"{NarrativeContinuityText.Domain(overlay.Domain)}：{overlay.Text}"),
                    PryUi.Hint($"{NarrativeContinuityText.Status(overlay.Status)} · 变化版本 {overlay.Revision} · 应用时近况版本 {overlay.AppliedStateRevision}\n{NarrativeContinuityText.Source(overlay.Source)}") } };
                if (overlay.CanRevert && overlay.Domain.ToLowerInvariant() is "scene" or "mood" or "motive")
                {
                    var revert = new Button { Content = "撤销这项变化" };
                    var snapshot = _snapshot;
                    revert.Click += async (_, _) => { revert.IsEnabled = false; try { await RevertAsync(snapshot, overlay); } finally { revert.IsEnabled = true; } };
                    row.Children.Add(revert);
                }
                _overlays.Children.Add(PryUi.Section(row));
            }
            foreach (var experience in _snapshot.Experiences.Take(40))
                _history.Children.Add(Line($"表达参考：{experience.Text}\n{NarrativeContinuityText.Status(experience.Status)} · {NarrativeContinuityText.Source(experience.Source)}"));
            foreach (var inherited in _snapshot.Inheritance.Take(40))
                _history.Children.Add(Line($"继承项：{inherited.Item} · 结果：{inherited.Outcome}\n{NarrativeContinuityText.Reason(inherited.Reason)}"));
            if (first) FillDraft();
            _status.Text = "已读取当前版本。人工编辑内容保持原样，保存前请核对。"; _error.IsVisible = false;
            return true;
        }
        catch (Exception ex) { ShowError(ex, "近况读取失败，显示内容可能已过期。"); return false; }
    }
    private string Key(string operation) => _keys.TryGetValue(operation, out var key) ? key : _keys[operation] = Guid.NewGuid().ToString("N");
    private async Task SaveAsync()
    {
        if (_snapshot is not { } snapshot) { _status.Text = "请先读取近况。"; return; }
        var text = _draft.Text?.Trim() ?? ""; var domain = Domain;
        if (text.Length > 320 || (text.Length == 0 && domain != "motive"))
        { _status.Text = "近况最多 320 字；场景和心情不能为空，动机可清空表示结束。"; return; }
        _save.IsEnabled = false;
        try
        {
            var result = await _api.EditNarrativeStateAsync(_character, new EditNarrativeStateRequest(snapshot.CanonRevision, snapshot.StateRevision,
                domain, text, Key($"edit/{snapshot.CanonRevision}/{snapshot.StateRevision}/{domain}/{text}")));
            var refreshed = await LoadAsync();
            _status.Text = NarrativeContinuityText.Mutation(result) + (refreshed ? "。" : "；刷新失败，请重新读取。");
        }
        catch (Exception ex) { ShowError(ex, "保存未确认或版本已变化。编辑内容保留，请先重新读取核对；不会覆盖新版本或自动重试。"); }
        finally { _save.IsEnabled = true; }
    }
    private async Task RevertAsync(NarrativeContinuityResponse snapshot, NarrativeOverlayResponse overlay)
    {
        try
        {
            var result = await _api.RevertNarrativeStateAsync(_character, overlay.Id, new RevertNarrativeStateRequest(snapshot.CanonRevision,
                snapshot.StateRevision, overlay.Source.Revision, Key($"revert/{snapshot.CanonRevision}/{snapshot.StateRevision}/{overlay.Id}/{overlay.Source.Revision}")));
            var refreshed = await LoadAsync(); _status.Text = NarrativeContinuityText.Mutation(result) + (refreshed ? "。" : "；刷新失败，请重新读取。");
        }
        catch (Exception ex) { ShowError(ex, "撤销未确认或版本已变化，请先读取最新近况核对；不会自动重试。"); }
    }
    private void ShowError(Exception ex, string text) { _status.Text = text; _error.Child = NoticeContentFactory.Create(ex).Content; _error.IsVisible = true; }
    private static TextBlock Line(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
