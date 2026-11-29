using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App;

internal sealed class InteractionProfilePanel : UserControl
{
    private readonly PryBackendClient _api;
    private readonly string _characterId;
    private readonly StackPanel _pokeRows = new() { Spacing = 0 };
    private readonly StackPanel _actions = new() { Spacing = 14 };
    private readonly NumericUpDown _cooldown = new() { Minimum = 0, Maximum = 300, Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted") };
    private int _schemaVersion = 1;
    private bool _loaded;

    public InteractionProfilePanel(PryBackendClient api, string characterId)
    {
        _api = api;
        _characterId = characterId;

        var form = new StackPanel { Spacing = 16 };
        form.Children.Add(PryUi.Heading("互动动作与戳一戳"));
        form.Children.Add(PryUi.Hint("为当前角色设置互动与表格化回复库。此处独立保存，内置角色的修改会作为用户覆盖保留。"));

        var cooldownRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "互动冷却（秒）", FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Foreground = PryVisualTheme.Get("Muted") },
                _cooldown
            }
        };
        form.Children.Add(cooldownRow);
        form.Children.Add(PryUi.Divider());

        // 1. Poke Replies Table
        var pokeHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    Children = { PryUi.SubHeading("戳一戳回复表"), PryUi.Hint("双击头像或戳桌宠时按权重随机挑选一条已启用的回复。") }
                },
                MakeButton("+ 添加一行回复", () => AddReplyRow(_pokeRows, null))
            }
        };
        Grid.SetColumn(pokeHeader.Children[1], 1);
        form.Children.Add(pokeHeader);
        form.Children.Add(BuildReplyTableFrame(_pokeRows));

        form.Children.Add(PryUi.Divider());

        // 2. Other Custom Actions (each with its own compact Reply Table!)
        var actionsHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    Children = { PryUi.SubHeading("其他互动动作"), PryUi.Hint("例如摸摸头、抱一抱等自定义互动，每个动作的回复同样以紧凑表格维护。") }
                },
                MakeButton("+ 添加动作", () => AddActionCard(null))
            }
        };
        Grid.SetColumn(actionsHeader.Children[1], 1);
        form.Children.Add(actionsHeader);
        form.Children.Add(_actions);

        var save = new Button { Content = "保存互动配置", Classes = { "primary" }, CornerRadius = new CornerRadius(15), HorizontalAlignment = HorizontalAlignment.Left };
        save.Click += async (_, _) =>
        {
            if (!_loaded) return;
            form.IsEnabled = false;
            try
            {
                var request = new SaveInteractionProfileRequest(
                    _schemaVersion,
                    (int)(_cooldown.Value ?? 0),
                    ExtractReplies(_pokeRows),
                    _actions.Children.Cast<Border>().Select(x => ((ActionDraft)x.Tag!).Value()).ToArray());
                var response = await _api.SaveInteractionProfileAsync(_characterId, request);
                Display(response);
                _status.Text = "互动配置已保存";
            }
            catch (Exception ex) { _status.Text = $"保存失败，编辑内容已保留：{ex.Message}"; }
            finally { form.IsEnabled = true; }
        };

        var retry = new Button { Content = "重试读取", IsVisible = false };
        form.Children.Add(PryUi.Actions(save, retry));
        form.Children.Add(_status);
        Content = PryUi.Section(form);

        async Task LoadAsync()
        {
            if (_loaded) return;
            form.IsEnabled = false;
            try
            {
                Display(await _api.GetInteractionProfileAsync(_characterId));
                _loaded = true;
                retry.IsVisible = false;
                _status.Text = "";
            }
            catch (Exception ex)
            {
                _status.Text = $"互动配置读取失败：{ex.Message}";
                retry.IsVisible = true;
            }
            finally
            {
                form.IsEnabled = true;
                save.IsEnabled = _loaded;
            }
        }

        AttachedToVisualTree += async (_, _) => await LoadAsync();
        retry.Click += async (_, _) => await LoadAsync();
    }

    private static Border BuildReplyTableFrame(StackPanel rowsPanel)
    {
        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("52,*,92,108"),
            ColumnSpacing = 8,
            Margin = new Thickness(12, 8)
        };
        headerGrid.Children.Add(HeaderCell("启用", HorizontalAlignment.Center));
        var textHead = HeaderCell("回复正文", HorizontalAlignment.Left); Grid.SetColumn(textHead, 1); headerGrid.Children.Add(textHead);
        var weightHead = HeaderCell("权重", HorizontalAlignment.Center); Grid.SetColumn(weightHead, 2); headerGrid.Children.Add(weightHead);
        var opsHead = HeaderCell("排序 / 删除", HorizontalAlignment.Right); Grid.SetColumn(opsHead, 3); headerGrid.Children.Add(opsHead);

        var headerBar = new Border
        {
            Background = PryVisualTheme.Get("Sidebar"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerGrid
        };

        var body = new StackPanel { Spacing = 0, Children = { headerBar, rowsPanel } };
        return new Border
        {
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Background = PryVisualTheme.Get("Card"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(1),
            Child = body
        };
    }

    private static TextBlock HeaderCell(string label, HorizontalAlignment align) => new()
    {
        Text = label,
        FontSize = 11.5,
        FontWeight = FontWeight.SemiBold,
        Foreground = PryVisualTheme.Get("Muted"),
        HorizontalAlignment = align,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Button MakeButton(string text, Action action)
    {
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Left,
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(12, 0),
            CornerRadius = new CornerRadius(12),
            FontSize = 12.5
        };
        if (text.StartsWith("移除")) button.Classes.Add("danger");
        button.Click += (_, _) => action();
        return button;
    }

    private static Button MakeMiniIconButton(string text, string tip, Action action, bool danger = false)
    {
        var btn = new Button
        {
            Content = text,
            Width = 28,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(7),
            FontSize = 12
        };
        if (danger) btn.Classes.Add("danger");
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => action();
        return btn;
    }

    private void Display(InteractionProfileResponse profile)
    {
        _schemaVersion = profile.SchemaVersion;
        _cooldown.Value = profile.CooldownSeconds;
        _pokeRows.Children.Clear();
        _actions.Children.Clear();
        foreach (var reply in profile.PokeReplies) AddReplyRow(_pokeRows, reply);
        foreach (var action in profile.Actions) AddActionCard(action);
    }

    private static void AddReplyRow(StackPanel rowsPanel, InteractionReplyPresetDto? reply)
    {
        var enabled = new CheckBox
        {
            IsChecked = reply?.Enabled ?? true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var text = new TextBox
        {
            Text = reply?.Text,
            Watermark = "输入回复台词…",
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            MinHeight = 32,
            Padding = new Thickness(8, 5),
            FontSize = 13
        };
        var weight = new NumericUpDown
        {
            Value = (decimal)(reply?.Weight ?? 1),
            Minimum = 0.1m,
            Maximum = 100m,
            Increment = 0.5m,
            MinHeight = 32,
            Height = 32,
            FontSize = 12.5,
            FormatString = "0.#"
        };

        var draft = new ReplyDraft(reply?.Id ?? Guid.NewGuid().ToString("N"), text, enabled, weight);

        Border rowBorder = null!;
        var ops = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                MakeMiniIconButton("↑", "上移", () => Move(rowsPanel, rowBorder, -1)),
                MakeMiniIconButton("↓", "下移", () => Move(rowsPanel, rowBorder, 1)),
                MakeMiniIconButton("×", "删除此行", () => rowsPanel.Children.Remove(rowBorder), danger: true)
            }
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("52,*,92,108"),
            ColumnSpacing = 8,
            Margin = new Thickness(12, 6)
        };
        grid.Children.Add(enabled);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(weight, 2); grid.Children.Add(weight);
        Grid.SetColumn(ops, 3); grid.Children.Add(ops);

        rowBorder = new Border
        {
            Tag = draft,
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = Brushes.Transparent,
            Child = grid
        };
        rowsPanel.Children.Add(rowBorder);
    }

    private static void Move(StackPanel parent, Control item, int delta)
    {
        var at = parent.Children.IndexOf(item);
        var next = at + delta;
        if (next < 0 || next >= parent.Children.Count) return;
        parent.Children.RemoveAt(at);
        parent.Children.Insert(next, item);
    }

    private static InteractionReplyPresetDto[] ExtractReplies(StackPanel rowsPanel) =>
        rowsPanel.Children.Cast<Border>().Select(x =>
        {
            var draft = (ReplyDraft)x.Tag!;
            return new InteractionReplyPresetDto(draft.Id, draft.Text.Text ?? "", draft.Enabled.IsChecked == true, (double)(draft.Weight.Value ?? 1));
        }).ToArray();

    private void AddActionCard(InteractionActionDto? action)
    {
        var repliesPanel = new StackPanel { Spacing = 0 };
        foreach (var reply in action?.Replies ?? []) AddReplyRow(repliesPanel, reply);

        var nameBox = new TextBox { Text = action?.DisplayName, Watermark = "动作名称（例如：摸摸头）", MinHeight = 32 };
        var enabledBox = new CheckBox { Content = "启用", IsChecked = action?.Enabled ?? true, VerticalAlignment = VerticalAlignment.Center };
        var modeBox = new ComboBox
        {
            ItemsSource = new[] { "预设回复（查表随机）", "仅动作（无文字回复）" },
            SelectedIndex = action?.ResponseMode == "silent" ? 1 : 0,
            MinWidth = 176,
            MinHeight = 32
        };

        var draft = new ActionDraft(action?.Id ?? Guid.NewGuid().ToString("N"), nameBox, enabledBox, modeBox, action?.ExpressionIntent, repliesPanel);

        Border card = null!;
        var cardOps = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                MakeMiniIconButton("↑", "上移动作", () => Move(_actions, card, -1)),
                MakeMiniIconButton("↓", "下移动作", () => Move(_actions, card, 1)),
                MakeMiniIconButton("×", "移除此动作", () => _actions.Children.Remove(card), danger: true)
            }
        };

        var topRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            ColumnSpacing = 10
        };
        topRow.Children.Add(nameBox);
        Grid.SetColumn(modeBox, 1); topRow.Children.Add(modeBox);
        Grid.SetColumn(enabledBox, 2); topRow.Children.Add(enabledBox);
        Grid.SetColumn(cardOps, 3); topRow.Children.Add(cardOps);

        var replyTableArea = new StackPanel
        {
            Spacing = 8,
            IsVisible = modeBox.SelectedIndex == 0,
            Children =
            {
                BuildReplyTableFrame(repliesPanel),
                MakeButton("+ 添加回复行", () => AddReplyRow(repliesPanel, null))
            }
        };
        modeBox.SelectionChanged += (_, _) => replyTableArea.IsVisible = modeBox.SelectedIndex == 0;

        var form = new StackPanel { Spacing = 10, Children = { topRow, replyTableArea } };
        card = PryUi.InsetCard(form);
        card.Tag = draft;
        _actions.Children.Add(card);
    }

    private sealed record ReplyDraft(string Id, TextBox Text, CheckBox Enabled, NumericUpDown Weight);

    private sealed record ActionDraft(string Id, TextBox Name, CheckBox Enabled, ComboBox Mode, string? Expression, StackPanel RepliesPanel)
    {
        public InteractionActionDto Value() =>
            new(Id, Name.Text ?? "", Enabled.IsChecked == true, Mode.SelectedIndex == 1 ? "silent" : "preset", Expression, ExtractReplies(RepliesPanel));
    }
}
