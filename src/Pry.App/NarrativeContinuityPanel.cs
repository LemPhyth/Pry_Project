using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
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

    // Preserved private field names & types for NarrativeStateEditingContractTests & NarrativeContinuitySurfaceTests
    private readonly StackPanel _current = new() { Spacing = 8 }, _overlays = new() { Spacing = 10 }, _history = new() { Spacing = 8 };
    private readonly ComboBox _domain = new() { ItemsSource = new[] { "场景", "心情", "当前动机" }, SelectedIndex = 0, MinWidth = 140 };
    private readonly TextBox _draft = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 84, MaxLength = 320, Watermark = "输入人工修订后的近况描述…" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted") };
    private readonly Border _error = new() { IsVisible = false };
    private readonly Button _save = new() { Content = "保存此项近况", Classes = { "primary" }, CornerRadius = new CornerRadius(15), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Dictionary<string, string> _keys = [];

    private readonly TextBlock _versionBadge = new() { FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = PryVisualTheme.Get("BadgeText") };
    private readonly TextBlock _charCountText = new() { FontSize = 11.5, Foreground = PryVisualTheme.Get("Muted"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _overlaysHeading = new() { Text = "近期变化与撤销", FontSize = 14.5, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _historyHeading = new() { Text = "表达反馈经验与继承说明", FontSize = 14.5, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _overlaysEmpty = new() { Text = "暂无可撤销的近期近况变化。", FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted"), IsVisible = false };
    private readonly TextBlock _historyEmpty = new() { Text = "暂无表达反馈或继承记录。", FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted"), IsVisible = false };
    private readonly Border[] _domainCards = new Border[3];
    private readonly TextBlock[] _domainCardTexts = new TextBlock[3];

    public NarrativeContinuityPanel(PryBackendClient api, string character)
    {
        _api = api;
        _character = character;

        var refresh = new Button { Content = "↻ 读取最新近况", Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 0) };
        refresh.Click += async (_, _) => await LoadAsync();
        _domain.SelectionChanged += (_, _) =>
        {
            HighlightActiveDomainCard();
            FillDraft();
        };
        _draft.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty)
                _charCountText.Text = $"{(_draft.Text ?? "").Length} / 320 字";
        };
        _save.Click += async (_, _) => await SaveAsync();

        // Top Header with Version Pill & Refresh Button
        var versionPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 4),
            Background = PryVisualTheme.Get("BadgeSurface"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _versionBadge
        };
        _versionBadge.Text = "等待读取版本…";

        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 10,
            Children =
            {
                new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        PryUi.Heading("角色当前近况（新叙事）"),
                        PryUi.Hint("作者设定与运行中变化分开保存，点击任意状态卡片即可直接人工修订；刷新不会覆盖正在编辑的草稿。")
                    }
                },
                versionPill,
                refresh
            }
        };
        Grid.SetColumn(versionPill, 1);
        Grid.SetColumn(refresh, 2);

        // 3 Side-by-Side Interactive Status Cards: 场景 / 心情 / 当前动机
        var cardsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 12
        };
        var cardDefs = new (string Label, string Hint)[]
        {
            ("当前场景", "角色此刻所处的地点或情境"),
            ("当前心情", "角色此刻的整体情绪基调"),
            ("当前动机", "正在惦记或想做的事（可清空结束）")
        };
        for (var i = 0; i < 3; i++)
        {
            var idx = i;
            var valueText = new TextBlock
            {
                Text = "尚无记录",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13.5,
                LineHeight = 20,
                Foreground = PryVisualTheme.Get("Text"),
                MinHeight = 42
            };
            _domainCardTexts[idx] = valueText;

            var cardBody = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            new TextBlock { Text = cardDefs[idx].Label, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = PryVisualTheme.Get("Accent") },
                            new TextBlock { Text = "点此编辑", FontSize = 11, Foreground = PryVisualTheme.Get("Muted"), HorizontalAlignment = HorizontalAlignment.Right }
                        }
                    },
                    valueText,
                    new TextBlock { Text = cardDefs[idx].Hint, FontSize = 11, Foreground = PryVisualTheme.Get("Muted"), TextWrapping = TextWrapping.Wrap }
                }
            };
            Grid.SetColumn(((Grid)cardBody.Children[0]).Children[1], 1);

            var card = new Border
            {
                Padding = new Thickness(14, 12),
                CornerRadius = new CornerRadius(14),
                Background = PryVisualTheme.Get("Sidebar"),
                BorderBrush = PryVisualTheme.Get("Border"),
                BorderThickness = new Thickness(1),
                Child = cardBody
            };
            card.AttachedToVisualTree += (_, _) => card.Cursor ??= new Cursor(StandardCursorType.Hand);
            card.PointerPressed += (_, args) =>
            {
                if (!args.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
                _domain.SelectedIndex = idx;
                _draft.Focus();
            };
            _domainCards[idx] = card;
            Grid.SetColumn(card, idx);
            cardsGrid.Children.Add(card);
        }
        _current.Children.Add(cardsGrid);

        // Structured Editor Card
        var editorHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 12,
            Children =
            {
                new TextBlock { Text = "人工修订维度", FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                _domain,
                _charCountText
            }
        };
        Grid.SetColumn(_domain, 1);
        Grid.SetColumn(_charCountText, 2);
        _charCountText.Text = "0 / 320 字";

        var editorCard = PryUi.InsetCard(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                editorHeader,
                _draft,
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                    ColumnSpacing = 12,
                    Children = { _save, _status }
                },
                _error
            }
        });
        Grid.SetColumn(_status, 1);
        _status.VerticalAlignment = VerticalAlignment.Center;

        // Bottom 2 Structured History Sections
        var overlaysCard = PryUi.Section(new StackPanel
        {
            Spacing = 10,
            Children = { _overlaysHeading, _overlaysEmpty, _overlays }
        });

        var historyCard = PryUi.Section(new StackPanel
        {
            Spacing = 10,
            Children = { _historyHeading, _historyEmpty, _history }
        });

        Content = new StackPanel
        {
            Spacing = 16,
            Children =
            {
                PryUi.Section(new StackPanel { Spacing = 14, Children = { headerRow, _current, editorCard } }),
                overlaysCard,
                historyCard
            }
        };

        HighlightActiveDomainCard();
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    private string Domain => new[] { "scene", "mood", "motive" }[Math.Clamp(_domain.SelectedIndex, 0, 2)];

    private void HighlightActiveDomainCard()
    {
        var active = Math.Clamp(_domain.SelectedIndex, 0, 2);
        for (var i = 0; i < _domainCards.Length; i++)
        {
            if (_domainCards[i] is null) continue;
            var selected = i == active;
            _domainCards[i].Background = PryVisualTheme.Get(selected ? "Selection" : "Sidebar");
            _domainCards[i].BorderBrush = PryVisualTheme.Get(selected ? "Accent" : "Border");
            _domainCards[i].BorderThickness = new Thickness(selected ? 2 : 1);
        }
    }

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

            _versionBadge.Text = $"作者设定 v{_snapshot.CanonRevision} · 近况 v{_snapshot.StateRevision}";
            _domainCardTexts[0].Text = string.IsNullOrWhiteSpace(_snapshot.Scene) ? "尚无记录" : _snapshot.Scene;
            _domainCardTexts[1].Text = string.IsNullOrWhiteSpace(_snapshot.Mood) ? "尚无记录" : _snapshot.Mood;
            _domainCardTexts[2].Text = string.IsNullOrWhiteSpace(_snapshot.Motive) ? "尚无记录" : _snapshot.Motive;

            _overlays.Children.Clear();
            _history.Children.Clear();

            var overlayItems = _snapshot.Overlays.Take(40).ToArray();
            _overlaysHeading.Text = $"近期变化与撤销（{overlayItems.Length} 条）";
            _overlaysEmpty.IsVisible = overlayItems.Length == 0;
            foreach (var overlay in overlayItems)
            {
                // Preserve Border -> StackPanel -> optional revert Button shape for NarrativeContinuitySurfaceTests
                var row = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        Line($"{NarrativeContinuityText.Domain(overlay.Domain)}：{overlay.Text}"),
                        PryUi.Hint($"{NarrativeContinuityText.Status(overlay.Status)} · 变化版本 {overlay.Revision} · 应用时近况版本 {overlay.AppliedStateRevision}\n{NarrativeContinuityText.Source(overlay.Source)}")
                    }
                };
                if (overlay.CanRevert && overlay.Domain.ToLowerInvariant() is "scene" or "mood" or "motive")
                {
                    var revert = new Button { Content = "撤销这项变化", HorizontalAlignment = HorizontalAlignment.Left, Height = 30, MinHeight = 30, CornerRadius = new CornerRadius(12), FontSize = 12 };
                    var snapshot = _snapshot;
                    revert.Click += async (_, _) =>
                    {
                        revert.IsEnabled = false;
                        try { await RevertAsync(snapshot, overlay); }
                        finally { revert.IsEnabled = true; }
                    };
                    row.Children.Add(revert);
                }
                _overlays.Children.Add(PryUi.InsetCard(row));
            }

            var experiences = _snapshot.Experiences.Take(40).ToArray();
            var inheritances = _snapshot.Inheritance.Take(40).ToArray();
            _historyHeading.Text = $"表达反馈经验与继承说明（{experiences.Length + inheritances.Length} 条）";
            _historyEmpty.IsVisible = experiences.Length == 0 && inheritances.Length == 0;
            foreach (var experience in experiences)
                _history.Children.Add(PryUi.InsetCard(Line($"表达参考：{experience.Text}\n{NarrativeContinuityText.Status(experience.Status)} · {NarrativeContinuityText.Source(experience.Source)}")));
            foreach (var inherited in inheritances)
                _history.Children.Add(PryUi.InsetCard(Line($"继承项：{inherited.Item} · 结果：{inherited.Outcome}\n{NarrativeContinuityText.Reason(inherited.Reason)}")));

            if (first) FillDraft();
            _status.Text = "已读取当前版本。人工编辑内容保持原样，保存前请核对。";
            _error.IsVisible = false;
            return true;
        }
        catch (Exception ex)
        {
            ShowError(ex, "近况读取失败，显示内容可能已过期。");
            return false;
        }
    }

    private string Key(string operation) => _keys.TryGetValue(operation, out var key) ? key : _keys[operation] = Guid.NewGuid().ToString("N");

    private async Task SaveAsync()
    {
        if (_snapshot is not { } snapshot) { _status.Text = "请先读取近况。"; return; }
        var text = _draft.Text?.Trim() ?? "";
        var domain = Domain;
        if (text.Length > 320 || (text.Length == 0 && domain != "motive"))
        {
            _status.Text = "近况最多 320 字；场景和心情不能为空，动机可清空表示结束。";
            return;
        }
        _save.IsEnabled = false;
        try
        {
            var result = await _api.EditNarrativeStateAsync(_character, new EditNarrativeStateRequest(
                snapshot.CanonRevision, snapshot.StateRevision,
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
            var result = await _api.RevertNarrativeStateAsync(_character, overlay.Id, new RevertNarrativeStateRequest(
                snapshot.CanonRevision, snapshot.StateRevision, overlay.Source.Revision,
                Key($"revert/{snapshot.CanonRevision}/{snapshot.StateRevision}/{overlay.Id}/{overlay.Source.Revision}")));
            var refreshed = await LoadAsync();
            _status.Text = NarrativeContinuityText.Mutation(result) + (refreshed ? "。" : "；刷新失败，请重新读取。");
        }
        catch (Exception ex) { ShowError(ex, "撤销未确认或版本已变化，请先读取最新近况核对；不会自动重试。"); }
    }

    private void ShowError(Exception ex, string text)
    {
        _status.Text = text;
        _error.Child = NoticeContentFactory.Create(ex).Content;
        _error.IsVisible = true;
    }

    private static TextBlock Line(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20 };
}
