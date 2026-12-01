using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;
using Pry.Core.Prompting;

namespace Pry.App;

internal sealed class PryMessengerCharacterWindow : UserControl
{
    private sealed class PresetDialogueDraft
    {
        public string User { get; set; } = "";
        public string Assistant { get; set; } = "";
    }

    private const string BuiltInPresetCharacterId = "author-character";

    private readonly PryBackendClient _api;
    private readonly UiBitmapCache? _bitmaps;
    private readonly List<CharacterSummaryResponse> _allCharacters = [];
    private readonly TextBox _rosterSearch = new() { Watermark = "搜索角色…", FontSize = 13, MinHeight = 32 };
    private readonly ListBox _list = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly Border _restorePresetCard;
    private readonly Button _resetPresetBtn;

    private readonly TextBox _name = Field("例如：普莱");
    private readonly TextBox _cardName = Field("例如：普莱-正式-v1");
    private readonly TextBox _userName = Field("例如：你 / 笨蛋");
    private readonly TextBox _relationship = Area("例如：和你熟络的损友兼日常陪伴者，嘴硬傲娇但其实很在意你", 56, 5000);
    private readonly TextBox _identity = Area("例如：魔界成绩优异的傲娇冒失猫娘公主，如今在桌面小世界陪你聊天", 68, 10000);
    private readonly TextBox _personality = Area("例如：嘴硬心软、有点冒失笨拙、胜负欲强、被夸会害羞反驳", 68, 10000);
    private readonly TextBox _hobbiesAndHabits = Area("例如：喜欢打游戏、偶尔熬夜、爱吃甜食，有着普通小女生的日常小习惯", 60, 5000);
    private readonly TextBox _speech = Area("例如：像熟人日常聊天一样简短自然、带一点傲娇口吻和轻快反问，不说播音腔和鸡汤", 68, 5000);
    private readonly TextBox _greeting = Area("新开对话时她的第一句问候", 56, 2000);
    private readonly TextBox _rules = Area("每行一条，例如：\n始终保持固定角色身份\n不替用户决定动作或感受", 96, 4000);
    private readonly TextBox _facts = Area("每行一条不可擅自篡改的既定事实或背景设定", 96, 4000);

    private readonly TextBox _legacyPrompt = Area("完整 System Prompt（原样作为角色核心系统设定）", 230, 30000);
    private readonly List<PresetDialogueDraft> _presetDialogues = [];
    private readonly StackPanel _presetDialoguesHost = new() { Spacing = 10 };
    private readonly TextBlock _presetEmptyHint = new()
    {
        Text = "尚未添加预设示例对话。点击下方「+ 添加一组预设 User / Assistant 对话」可预先示范角色口吻与互动风格。",
        FontSize = 12,
        Foreground = PryVisualTheme.Get("Muted"),
        TextWrapping = TextWrapping.Wrap
    };

    private readonly TextBox _previewBox = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 140,
        MaxHeight = 280,
        FontSize = 12.5
    };

    private readonly StackPanel _structuredPanel = new() { Spacing = 12 };
    private readonly StackPanel _legacyPanel = new() { Spacing = 14, IsVisible = false };
    private readonly StackPanel _basicTabBody = new() { Spacing = 16 };
    private readonly StackPanel _interactionTabBody = new() { Spacing = 16, IsVisible = false };
    private readonly StackPanel _continuityTabBody = new() { Spacing = 16, IsVisible = false };
    private readonly Button _basicTabBtn;
    private readonly Button _interactionTabBtn;
    private readonly Button _continuityTabBtn;

    // Mutually-exclusive radio-style mode selector cards
    private readonly Border _structuredCard;
    private readonly Border _legacyCard;
    private readonly TextBlock _structuredRadioDot = new() { FontSize = 14, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _legacyRadioDot = new() { FontSize = 14, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _structuredStateBadge;
    private readonly Border _legacyStateBadge;
    private readonly TextBlock _structuredStateBadgeText = new() { FontSize = 11.5, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _legacyStateBadgeText = new() { FontSize = 11.5, FontWeight = FontWeight.SemiBold };

    private readonly Border _bannerModeBadge;
    private readonly TextBlock _bannerModeBadgeText = new() { FontSize = 11.5, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _status = new() { Foreground = PryVisualTheme.Get("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    private readonly Image _avatarPreview = new() { Width = 72, Height = 72, Stretch = Stretch.UniformToFill, IsVisible = false };
    private readonly TextBlock _avatarFallback = new() { Text = "P", FontSize = 26, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _bannerTitle = new() { Text = "选择或新建角色", FontSize = 19, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _bannerSubtitle = new() { Text = "在这里定义你希望相伴的角色形象与性格。", FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted") };

    private CharacterResponse? _selected;
    private string? _avatarMediaId;
    private byte[]? _lastPickedAvatarBytes;
    private string _lastPickedAvatarName = "character-avatar.png";
    private string _lastPickedAvatarMime = "image/png";
    private bool _clearAvatar;
    private readonly Button _recropAvatarBtn;
    private CharacterPromptMode _promptMode = CharacterPromptMode.Structured;
    private bool _suppressPreviewRefresh;
    private readonly ContentControl _interactionHost = new();
    private readonly ContentControl _continuityHost = new();
    private readonly bool _narrator;

    public PryMessengerCharacterWindow(PryBackendClient api) : this(api, false, null) { }
    public PryMessengerCharacterWindow(PryBackendClient api, bool narrator) : this(api, narrator, null) { }
    public PryMessengerCharacterWindow(PryBackendClient api, bool narrator, UiBitmapCache? bitmaps)
    {
        _narrator = narrator;
        _api = api;
        _bitmaps = bitmaps;
        Background = PryVisualTheme.Get("Canvas");
        RenderOptions.SetBitmapInterpolationMode(_avatarPreview, BitmapInterpolationMode.HighQuality);

        var add = MakeButton("+ 新建角色", NewCharacter, primary: true);
        add.CornerRadius = new CornerRadius(16);
        var chooseAvatar = MakeButton("选择头像", ChooseAvatarAsync);
        _recropAvatarBtn = MakeButton("裁剪当前头像", RecropAvatarAsync);
        _recropAvatarBtn.IsEnabled = false;
        var clearAvatar = MakeButton("移除头像", ClearAvatar);
        _resetPresetBtn = MakeButton("恢复预设默认", ResetPresetAsync);
        _resetPresetBtn.IsVisible = false;
        ToolTip.SetTip(_resetPresetBtn, "将内置角色「普莱」的人设、预设对话与默认头像还原为初始版本");
        var restorePresetBtn = MakeButton("+ 立即补充预设角色「普莱」", () => RestorePresetAsync(resetIfExists: false), primary: true);
        restorePresetBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        restorePresetBtn.CornerRadius = new CornerRadius(12);
        _restorePresetCard = new Border
        {
            IsVisible = false,
            Background = PryVisualTheme.Get("Selection"),
            BorderBrush = PryVisualTheme.Get("Accent"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock
                    {
                        Text = "内置预设角色「普莱」当前不在列表中",
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = PryVisualTheme.Get("Text"),
                        TextWrapping = TextWrapping.Wrap
                    },
                    restorePresetBtn
                }
            }
        };
        var save = MakeButton("保存角色", () => SaveAsync(false), primary: true);
        save.CornerRadius = new CornerRadius(16);
        var saveAndUse = MakeButton("保存并开始聊天", () => SaveAsync(true));
        var remove = MakeButton("删除角色", DeleteAsync);
        remove.Classes.Add("danger");
        var close = MakeButton("完成", () => CloseRequested?.Invoke());

        _rosterSearch.TextChanged += (_, _) => RenderRoster(_selected?.Id);
        _list.SelectionChanged += async (_, _) =>
        {
            if ((_list.SelectedItem as ListBoxItem)?.Tag is CharacterSummaryResponse item) await LoadCharacterAsync(item.Id);
        };
        _list.DoubleTapped += (_, _) =>
        {
            if ((_list.SelectedItem as ListBoxItem)?.Tag is CharacterSummaryResponse item) CharacterActivated?.Invoke(item);
        };

        foreach (var box in new[] { _name, _userName, _relationship, _identity, _personality, _hobbiesAndHabits, _speech, _rules, _facts, _legacyPrompt })
            box.TextChanged += (_, _) => RefreshEffectivePromptPreview();

        // Left Contacts Roster Column
        var leftHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { PryUi.Heading("角色与好友"), add }
        };
        Grid.SetColumn(add, 1);
        var left = new Border
        {
            Background = PryVisualTheme.Get("Sidebar"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"),
                RowSpacing = 10,
                Margin = new Thickness(16, 16, 16, 14),
                Children =
                {
                    leftHeader,
                    _rosterSearch,
                    _list,
                    _restorePresetCard,
                    PryUi.Hint("双击角色可直接发起新对话；内置预设角色支持自由修改或删除，误删可一键补充。")
                }
            }
        };
        var leftGrid = (Grid)left.Child;
        Grid.SetRow(_rosterSearch, 1);
        Grid.SetRow(_list, 2);
        Grid.SetRow(_restorePresetCard, 3);
        Grid.SetRow(leftGrid.Children[4], 4);

        // Mutually-exclusive mode selector cards (only ONE mode is ever sent to the model!)
        _structuredStateBadge = CreatePill(_structuredStateBadgeText);
        _legacyStateBadge = CreatePill(_legacyStateBadgeText);
        _structuredCard = CreateModeSelectorCard(
            _structuredRadioDot,
            "结构化设定模式",
            _structuredStateBadge,
            "程序仅使用下方结构化字段按现代模板自动组装角色设定；不会发送「完整提示词」页内容。",
            () => SetPromptMode(CharacterPromptMode.Structured));
        _legacyCard = CreateModeSelectorCard(
            _legacyRadioDot,
            "完整提示词模式",
            _legacyStateBadge,
            "程序仅使用你手写的 System Prompt 与预设 User / Assistant 示例对话；不会发送结构化字段。",
            () => SetPromptMode(CharacterPromptMode.Legacy));

        var modeSelectorGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 12
        };
        modeSelectorGrid.Children.Add(_structuredCard);
        Grid.SetColumn(_legacyCard, 1);
        modeSelectorGrid.Children.Add(_legacyCard);

        var modeHeader = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                PryUi.SubHeading("提示词载入模式（二选一互斥生效）"),
                PryUi.Hint("两种模式不会同时混用——带「当前生效」高亮边框的卡片即为此角色实际发给模型的设定；切换模式不会清空另一侧已填草稿。")
            }
        };

        // Structured mode panel (upgraded modern template fields)
        var callAndRelRow = new Grid { ColumnDefinitions = new ColumnDefinitions("1*,1.6*"), ColumnSpacing = 12 };
        var userNameField = PryUi.Field("角色对你的称呼", _userName);
        var relationField = PryUi.Field("与用户的关系定位（推荐）", _relationship);
        Grid.SetColumn(relationField, 1);
        callAndRelRow.Children.Add(userNameField);
        callAndRelRow.Children.Add(relationField);

        var rulesAndFactsRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        var rulesField = PryUi.Field("行为边界（每行一条）", _rules);
        var factsField = PryUi.Field("世界观与既定事实（每行一条）", _facts);
        Grid.SetColumn(factsField, 1);
        rulesAndFactsRow.Children.Add(rulesField);
        rulesAndFactsRow.Children.Add(factsField);

        _structuredPanel.Children.Add(callAndRelRow);
        _structuredPanel.Children.Add(PryUi.Field("身份与背景", _identity));
        _structuredPanel.Children.Add(PryUi.Field("核心性格与反差", _personality));
        _structuredPanel.Children.Add(PryUi.Field("喜好与日常习惯（提升日常陪伴感）", _hobbiesAndHabits));
        _structuredPanel.Children.Add(PryUi.Field("说话风格与口癖", _speech));
        _structuredPanel.Children.Add(rulesAndFactsRow);

        // Full Prompt / Legacy mode panel (System Prompt + Preset User/Assistant Dialogues)
        var generateFromStructuredBtn = MakeButton("从结构化字段生成草稿", CopyStructuredIntoLegacyPrompt);
        var legacyHeaderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        legacyHeaderRow.Children.Add(PryUi.SubHeading("System Prompt（完整角色系统设定）"));
        Grid.SetColumn(generateFromStructuredBtn, 1);
        legacyHeaderRow.Children.Add(generateFromStructuredBtn);

        var addPresetBtn = MakeButton("+ 添加一组预设对话", () =>
        {
            if (_presetDialogues.Count >= 12) { _status.Text = "最多支持添加 12 组预设对话。"; return; }
            _presetDialogues.Add(new PresetDialogueDraft());
            RenderPresetDialogues();
            RefreshEffectivePromptPreview();
        });
        var presetHeaderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        presetHeaderRow.Children.Add(PryUi.SubHeading("预设 User / Assistant 示例对话（角色语气校准）"));
        Grid.SetColumn(addPresetBtn, 1);
        presetHeaderRow.Children.Add(addPresetBtn);

        _legacyPanel.Children.Add(legacyHeaderRow);
        _legacyPanel.Children.Add(PryUi.Hint("此段文字原样作为角色核心 System Prompt；程序仅在其后追加长期记忆、近况与结构化输出要求。"));
        _legacyPanel.Children.Add(_legacyPrompt);
        _legacyPanel.Children.Add(PryUi.Divider());
        _legacyPanel.Children.Add(presetHeaderRow);
        _legacyPanel.Children.Add(PryUi.Hint("按传统 AI 对话习惯预先放入 1～3 组 User / Assistant 示范回合：请求模型时会作为真实多轮 user / assistant 消息注入，并自动适配当前结构化输出格式，强力固定说话口吻（不会污染真实聊天记录，最多 12 组）。"));
        _legacyPanel.Children.Add(_presetEmptyHint);
        _legacyPanel.Children.Add(_presetDialoguesHost);

        // Live Effective Prompt Preview Expander
        var previewExpander = new Expander
        {
            Header = "预览当前实际生效的角色提示词（所见即所发）",
            IsExpanded = false,
            Content = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(0, 8, 0, 0),
                Children =
                {
                    PryUi.Hint("以下为当前选中模式下实际送入模型的角色核心部分（运行时后端还会按需拼接长期记忆、近况和输出格式约束）："),
                    _previewBox
                }
            }
        };

        // Hero Banner Card
        _bannerModeBadge = CreatePill(_bannerModeBadgeText);
        var avatarBox = new Border
        {
            Width = 74, Height = 74, CornerRadius = new CornerRadius(37),
            Background = PryVisualTheme.Get("Selection"),
            BorderBrush = PryVisualTheme.Get("Border"), BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = new Grid { Children = { _avatarFallback, _avatarPreview } }
        };
        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _bannerTitle, _bannerModeBadge }
        };
        var bannerInfo = new StackPanel
        {
            Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                titleRow, _bannerSubtitle,
                new WrapPanel { Orientation = Orientation.Horizontal, Children = { chooseAvatar, _recropAvatarBtn, clearAvatar, _resetPresetBtn } }
            }
        };
        chooseAvatar.Margin = new Thickness(0, 0, 8, 4);
        _recropAvatarBtn.Margin = new Thickness(0, 0, 8, 4);
        clearAvatar.Margin = new Thickness(0, 0, 8, 4);
        _resetPresetBtn.Margin = new Thickness(0, 0, 0, 4);
        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 18, Children = { avatarBox, bannerInfo } };
        Grid.SetColumn(bannerInfo, 1);

        // Three dedicated tabs: Basic Profile | Interaction & Poke Tables | Narrative Continuity Page
        _basicTabBtn = MakeButton("基本人设与提示词", () => SwitchProfileTab(0));
        _interactionTabBtn = MakeButton("互动动作与戳一戳", () => SwitchProfileTab(1));
        _continuityTabBtn = MakeButton("当前近况（新叙事）", () => SwitchProfileTab(2));
        _basicTabBtn.CornerRadius = new CornerRadius(15);
        _interactionTabBtn.CornerRadius = new CornerRadius(15);
        _continuityTabBtn.CornerRadius = new CornerRadius(15);
        _continuityTabBtn.IsVisible = _narrator;
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _basicTabBtn, _interactionTabBtn, _continuityTabBtn } };

        var identityRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14 };
        var nameField = PryUi.Field("角色名称", _name);
        var cardField = PryUi.Field("卡片名称", _cardName);
        Grid.SetColumn(cardField, 1);
        identityRow.Children.Add(nameField);
        identityRow.Children.Add(cardField);

        var basicCard = PryUi.Section(new StackPanel
        {
            Spacing = 14,
            Children =
            {
                identityRow,
                PryUi.Divider(),
                modeHeader,
                modeSelectorGrid,
                PryUi.Divider(),
                _structuredPanel,
                _legacyPanel,
                PryUi.Divider(),
                previewExpander,
                PryUi.Field("初次问候（新开会话的首句开场白）", _greeting)
            }
        });
        _basicTabBody.Children.Add(basicCard);

        _interactionTabBody.Children.Add(_interactionHost);
        _continuityTabBody.Children.Add(_continuityHost);

        var form = new StackPanel
        {
            Spacing = 16, Margin = new Thickness(26, 20, 26, 30), MaxWidth = 940, HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { PryUi.Section(bannerGrid), tabRow, _basicTabBody, _interactionTabBody, _continuityTabBody }
        };

        var actions = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { saveAndUse, save, close } };
        foreach (var action in actions.Children) action.Margin = new Thickness(8, 0, 0, 0);
        var footerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto"), RowSpacing = 8 };
        Grid.SetColumnSpan(_status, 2); footerGrid.Children.Add(_status);
        Grid.SetRow(remove, 1); footerGrid.Children.Add(remove);
        Grid.SetRow(actions, 1); Grid.SetColumn(actions, 1); footerGrid.Children.Add(actions);

        var right = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        right.Children.Add(new ScrollViewer { Content = form });
        var footerSurface = PryUi.Footer(footerGrid);
        Grid.SetRow(footerSurface, 1); right.Children.Add(footerSurface);

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("296,*"), Children = { left, right } };
        Grid.SetColumn(right, 1);
        Content = root;
        SwitchProfileTab(0);
        SetPromptMode(CharacterPromptMode.Structured);
        RenderPresetDialogues();
        AttachedToVisualTree += async (_, _) => await ReloadAsync();
    }

    public bool Changed { get; private set; }
    public event Action? CloseRequested;
    public event Action<CharacterSummaryResponse>? CharacterActivated;

    private static TextBox Field(string watermark) => new() { Watermark = watermark, MaxLength = 200 };
    private static TextBox Area(string watermark, int minHeight = 68, int maxLength = 4000) => new() { Watermark = watermark, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = minHeight, MaxLength = maxLength };
    private static Button MakeButton(string text, Action action, bool primary = false) { var b = new Button { Content = text }; if (primary) b.Classes.Add("primary"); b.Click += (_, _) => action(); return b; }
    private static Button MakeButton(string text, Func<Task> action, bool primary = false) { var b = new Button { Content = text }; if (primary) b.Classes.Add("primary"); b.Click += async (_, _) => await action(); return b; }

    private static Border CreatePill(TextBlock text) => new()
    {
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(8, 2.5),
        VerticalAlignment = VerticalAlignment.Center,
        Child = text
    };

    private static Border CreateModeSelectorCard(TextBlock dot, string title, Border badge, string description, Action onSelect)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        header.Children.Add(dot);
        var titleText = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(titleText, 1); header.Children.Add(titleText);
        Grid.SetColumn(badge, 2); header.Children.Add(badge);

        var body = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                header,
                new TextBlock { Text = description, FontSize = 12, Foreground = PryVisualTheme.Get("Muted"), TextWrapping = TextWrapping.Wrap, LineHeight = 18 }
            }
        };

        var card = new Border
        {
            Padding = new Thickness(14, 12),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.5),
            Child = body
        };
        card.AttachedToVisualTree += (_, _) => card.Cursor ??= new Cursor(StandardCursorType.Hand);
        card.PointerPressed += (_, args) =>
        {
            if (!args.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
            onSelect();
        };
        return card;
    }

    private void SwitchProfileTab(int tabIndex)
    {
        var idx = Math.Clamp(tabIndex, 0, _narrator ? 2 : 1);
        _basicTabBody.IsVisible = idx == 0;
        _interactionTabBody.IsVisible = idx == 1;
        _continuityTabBody.IsVisible = idx == 2;
        _basicTabBtn.Classes.Set("primary", idx == 0);
        _interactionTabBtn.Classes.Set("primary", idx == 1);
        _continuityTabBtn.Classes.Set("primary", idx == 2);
        var active = idx == 0 ? _basicTabBody : (idx == 1 ? _interactionTabBody : _continuityTabBody);
        UiMotion.AnimateFadeSlide(active, fromY: 8, durationMs: 160);
    }

    private async Task ReloadAsync(string? selectId = null)
    {
        try
        {
            var items = await _api.GetCharactersAsync();
            _allCharacters.Clear();
            _allCharacters.AddRange(items);
            RenderRoster(selectId);
        }
        catch (Exception ex) { _status.Text = $"角色读取失败：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private void RenderRoster(string? selectId)
    {
        var query = _rosterSearch.Text?.Trim();
        var visible = string.IsNullOrWhiteSpace(query)
            ? _allCharacters
            : _allCharacters.Where(x => x.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) || x.CardName.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        _list.ItemsSource = visible.Select(CreateCharacterItem).ToArray();
        _restorePresetCard.IsVisible = !_allCharacters.Any(x => string.Equals(x.Id, BuiltInPresetCharacterId, StringComparison.Ordinal));
        _list.SelectedItem = _list.Items.Cast<ListBoxItem>().FirstOrDefault(item => (item.Tag as CharacterSummaryResponse)?.Id == selectId)
                             ?? _list.Items.Cast<ListBoxItem>().FirstOrDefault();
    }

    private async Task LoadCharacterAsync(string id)
    {
        try
        {
            _suppressPreviewRefresh = true;
            _selected = await _api.GetCharacterAsync(id);
            _resetPresetBtn.IsVisible = string.Equals(_selected.Id, BuiltInPresetCharacterId, StringComparison.Ordinal);
            _avatarMediaId = null; _clearAvatar = false; _lastPickedAvatarBytes = null;
            UpdateRecropAvatarButton();
            _bannerTitle.Text = _selected.Name;
            _bannerSubtitle.Text = string.IsNullOrWhiteSpace(_selected.CardName) ? "角色资料卡" : _selected.CardName;
            _avatarFallback.Text = string.IsNullOrWhiteSpace(_selected.Name) ? "P" : _selected.Name.Trim()[0].ToString();
            _interactionHost.Content = new InteractionProfilePanel(_api, id);
            _continuityHost.Content = _narrator ? new NarrativeContinuityPanel(_api, id) : null;

            _name.Text = _selected.Name;
            _cardName.Text = _selected.CardName;
            _userName.Text = _selected.UserName;
            _relationship.Text = _selected.Relationship;
            _identity.Text = _selected.Identity;
            _personality.Text = _selected.Personality;
            _hobbiesAndHabits.Text = _selected.HobbiesAndHabits;
            _speech.Text = _selected.SpeechStyle;
            _greeting.Text = _selected.Greeting;
            _rules.Text = string.Join(Environment.NewLine, _selected.BehavioralRules);
            _facts.Text = string.Join(Environment.NewLine, _selected.WorldFacts);
            _legacyPrompt.Text = _selected.LegacySystemPrompt;

            _presetDialogues.Clear();
            foreach (var pair in _selected.LegacyPresetDialogues)
                _presetDialogues.Add(new PresetDialogueDraft { User = pair.User, Assistant = pair.Assistant });
            RenderPresetDialogues();

            _suppressPreviewRefresh = false;
            SetPromptMode(_selected.PromptMode);

            _avatarPreview.Source = null; _avatarPreview.IsVisible = false; _avatarFallback.IsVisible = true;
            if (!string.IsNullOrWhiteSpace(_selected.AvatarUrl)) _ = LoadAvatarAsync(_selected.AvatarUrl);
            _status.Text = _selected.PromptMode == CharacterPromptMode.Legacy
                ? $"当前生效：完整提示词模式（System Prompt + {_presetDialogues.Count} 组预设示例对话）"
                : "当前生效：结构化设定模式（由现代模板组合人设字段）";
        }
        catch (Exception ex)
        {
            _suppressPreviewRefresh = false;
            _status.Text = $"角色读取失败：{PryErrorPresenter.Describe(ex).Headline}";
        }
    }

    private void NewCharacter()
    {
        _suppressPreviewRefresh = true;
        _selected = null; _resetPresetBtn.IsVisible = false; _avatarMediaId = null; _clearAvatar = false; _lastPickedAvatarBytes = null; _list.SelectedItem = null;
        UpdateRecropAvatarButton();
        _bannerTitle.Text = "新建角色";
        _bannerSubtitle.Text = "填写名称与人设（选择结构化模式或完整提示词模式），保存后即可开始聊天。";
        _avatarFallback.Text = "+"; _avatarFallback.IsVisible = true;
        _interactionHost.Content = PryUi.Section(PryUi.Hint("先保存角色，再配置互动动作。"));
        _continuityHost.Content = _narrator ? PryUi.Section(PryUi.Hint("先保存角色，再查看或修订该角色的新叙事近况。")) : null;
        foreach (var box in new[] { _name, _cardName, _relationship, _identity, _personality, _hobbiesAndHabits, _speech, _greeting, _rules, _facts, _legacyPrompt })
            box.Text = "";
        _presetDialogues.Clear();
        RenderPresetDialogues();
        _avatarPreview.Source = null; _avatarPreview.IsVisible = false;
        _userName.Text = "你";
        _suppressPreviewRefresh = false;
        SetPromptMode(CharacterPromptMode.Structured);
        SwitchProfileTab(0);
        _status.Text = "正在创建新的角色卡";
        _name.Focus();
    }

    private void SetPromptMode(CharacterPromptMode mode)
    {
        _promptMode = mode;
        var isStructured = mode == CharacterPromptMode.Structured;
        _structuredPanel.IsVisible = isStructured;
        _legacyPanel.IsVisible = !isStructured;

        ApplyModeCardStyle(_structuredCard, _structuredRadioDot, _structuredStateBadge, _structuredStateBadgeText, isStructured);
        ApplyModeCardStyle(_legacyCard, _legacyRadioDot, _legacyStateBadge, _legacyStateBadgeText, !isStructured);

        var unsavedSwitch = _selected is not null && _selected.PromptMode != mode;
        _bannerModeBadgeText.Text = (isStructured ? "当前生效：结构化设定" : "当前生效：完整提示词")
            + (unsavedSwitch ? "（未保存）" : "");
        _bannerModeBadge.Background = PryVisualTheme.Get(unsavedSwitch ? "Accent" : "BadgeSurface");
        _bannerModeBadgeText.Foreground = unsavedSwitch ? Brushes.White : PryVisualTheme.Get("BadgeText");

        RefreshEffectivePromptPreview();
    }

    private static void ApplyModeCardStyle(Border card, TextBlock dot, Border badge, TextBlock badgeText, bool active)
    {
        card.Background = PryVisualTheme.Get(active ? "Selection" : "Sidebar");
        card.BorderBrush = PryVisualTheme.Get(active ? "Accent" : "Border");
        card.BorderThickness = new Thickness(active ? 2 : 1);
        dot.Text = active ? "●" : "○";
        dot.Foreground = PryVisualTheme.Get(active ? "Accent" : "Muted");
        badge.Background = PryVisualTheme.Get(active ? "Accent" : "Card");
        badgeText.Text = active ? "当前生效" : "未启用";
        badgeText.Foreground = active ? Brushes.White : PryVisualTheme.Get("Muted");
    }

    private void CopyStructuredIntoLegacyPrompt()
    {
        var draft = BuildDraftCharacterDefinition();
        var generated = PromptBuilder.RenderStructuredCharacterCore(draft);
        _legacyPrompt.Text = generated;
        _status.Text = "已根据当前结构化字段生成完整 System Prompt 草稿，你现在可以自由修改润色并添加预设对话。";
        RefreshEffectivePromptPreview();
    }

    private void RenderPresetDialogues()
    {
        _presetDialoguesHost.Children.Clear();
        _presetEmptyHint.IsVisible = _presetDialogues.Count == 0;

        for (var i = 0; i < _presetDialogues.Count; i++)
        {
            var index = i;
            var pair = _presetDialogues[index];

            var upBtn = MakeButton("上移", () =>
            {
                if (index <= 0) return;
                (_presetDialogues[index - 1], _presetDialogues[index]) = (_presetDialogues[index], _presetDialogues[index - 1]);
                RenderPresetDialogues();
                RefreshEffectivePromptPreview();
            });
            upBtn.IsEnabled = index > 0;

            var downBtn = MakeButton("下移", () =>
            {
                if (index >= _presetDialogues.Count - 1) return;
                (_presetDialogues[index + 1], _presetDialogues[index]) = (_presetDialogues[index], _presetDialogues[index + 1]);
                RenderPresetDialogues();
                RefreshEffectivePromptPreview();
            });
            downBtn.IsEnabled = index < _presetDialogues.Count - 1;

            var delBtn = MakeButton("移除", () =>
            {
                _presetDialogues.RemoveAt(index);
                RenderPresetDialogues();
                RefreshEffectivePromptPreview();
            });
            delBtn.Classes.Add("danger");

            var rowHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            rowHeader.Children.Add(new TextBlock
            {
                Text = $"预设对话 #{index + 1}",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            var rowButtons = PryUi.Actions(upBtn, downBtn, delBtn);
            Grid.SetColumn(rowButtons, 1);
            rowHeader.Children.Add(rowButtons);

            var userBox = Area("User Prompt（用户示例输入，例如：早安，昨晚又熬夜打游戏了吧？）", 52, 4000);
            userBox.Text = pair.User;
            userBox.TextChanged += (_, _) =>
            {
                pair.User = userBox.Text ?? "";
                RefreshEffectivePromptPreview();
            };

            var assistantBox = Area("Assistant Prompt（角色示例回复，例如：才、才没有！我那是在研究战术推演……好吧困死本公主了）", 62, 4000);
            assistantBox.Text = pair.Assistant;
            assistantBox.TextChanged += (_, _) =>
            {
                pair.Assistant = assistantBox.Text ?? "";
                RefreshEffectivePromptPreview();
            };

            var card = new Border
            {
                Padding = new Thickness(14),
                CornerRadius = new CornerRadius(12),
                Background = PryVisualTheme.Get("Sidebar"),
                BorderBrush = PryVisualTheme.Get("Border"),
                BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        rowHeader,
                        PryUi.Field("User Prompt（用户示例输入）", userBox),
                        PryUi.Field("Assistant Prompt（角色示例回复）", assistantBox)
                    }
                }
            };
            _presetDialoguesHost.Children.Add(card);
        }
    }

    private CharacterDefinition BuildDraftCharacterDefinition() => new()
    {
        Id = _selected?.Id ?? "draft",
        Name = string.IsNullOrWhiteSpace(_name.Text) ? "角色" : _name.Text.Trim(),
        CardName = _cardName.Text?.Trim() ?? "",
        UserName = string.IsNullOrWhiteSpace(_userName.Text) ? "你" : _userName.Text.Trim(),
        Identity = _identity.Text?.Trim() ?? "",
        Relationship = _relationship.Text?.Trim() ?? "",
        Personality = _personality.Text?.Trim() ?? "",
        HobbiesAndHabits = _hobbiesAndHabits.Text?.Trim() ?? "",
        SpeechStyle = _speech.Text?.Trim() ?? "",
        BehavioralRules = Lines(_rules.Text),
        WorldFacts = Lines(_facts.Text),
        Greeting = _greeting.Text?.Trim() ?? "你好。",
        PromptMode = _promptMode,
        LegacySystemPrompt = _legacyPrompt.Text?.Trim() ?? "",
        LegacyPresetDialogues = _presetDialogues
            .Where(p => !string.IsNullOrWhiteSpace(p.User) || !string.IsNullOrWhiteSpace(p.Assistant))
            .Select(p => new CharacterPresetDialogue(p.User.Trim(), p.Assistant.Trim()))
            .ToArray()
    };

    private void RefreshEffectivePromptPreview()
    {
        if (_suppressPreviewRefresh) return;
        var draft = BuildDraftCharacterDefinition();
        var sb = new StringBuilder();
        if (_promptMode == CharacterPromptMode.Structured)
        {
            sb.AppendLine("【当前生效模式：结构化设定（完整提示词页与预设对话不会发送）】");
            sb.AppendLine();
            sb.Append(PromptBuilder.RenderStructuredCharacterCore(draft));
        }
        else
        {
            sb.AppendLine("【当前生效模式：完整提示词（结构化设定各字段不会发送）】");
            sb.AppendLine();
            sb.AppendLine("[System Prompt]");
            sb.AppendLine(string.IsNullOrWhiteSpace(draft.LegacySystemPrompt) ? "（尚未填写 System Prompt）" : draft.LegacySystemPrompt);
            if (draft.LegacyPresetDialogues.Count > 0)
            {
                sb.AppendLine();
                for (var i = 0; i < draft.LegacyPresetDialogues.Count; i++)
                {
                    var d = draft.LegacyPresetDialogues[i];
                    if (!string.IsNullOrWhiteSpace(d.User))
                        sb.AppendLine($"[预设 User #{i + 1}] {d.User}");
                    if (!string.IsNullOrWhiteSpace(d.Assistant))
                        sb.AppendLine($"[预设 Assistant #{i + 1}] {d.Assistant}");
                }
            }
        }
        _previewBox.Text = sb.ToString().TrimEnd();
    }

    private void UpdateRecropAvatarButton()
    {
        _recropAvatarBtn.IsEnabled = !_clearAvatar
            && (_lastPickedAvatarBytes is { Length: > 0 }
                || !string.IsNullOrWhiteSpace(_selected?.AvatarUrl)
                || _avatarPreview.IsVisible);
    }

    private async Task ChooseAvatarAsync()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider; if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择角色头像", AllowMultiple = false, FileTypeFilter = new[] { FilePickerFileTypes.ImageAll } });
        var file = files.FirstOrDefault(); var path = file?.TryGetLocalPath(); if (file is null || path is null) return;
        try
        {
            var rawBytes = await File.ReadAllBytesAsync(path);
            await CropAndUploadCharacterAvatarAsync(rawBytes, file.Name, Mime(path));
        }
        catch (Exception ex) { _status.Text = $"头像上传失败：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private async Task RecropAvatarAsync()
    {
        try
        {
            var sourceBytes = _lastPickedAvatarBytes;
            var sourceName = _lastPickedAvatarName;
            var sourceMime = _lastPickedAvatarMime;
            if (sourceBytes is null || sourceBytes.Length == 0)
            {
                var url = _selected?.AvatarUrl;
                if (string.IsNullOrWhiteSpace(url)) return;
                var downloaded = await _api.DownloadAsync(url);
                sourceBytes = downloaded.Bytes;
                sourceMime = string.IsNullOrWhiteSpace(downloaded.ContentType) ? "image/png" : downloaded.ContentType;
                sourceName = "character-avatar.png";
                _lastPickedAvatarBytes = sourceBytes;
                _lastPickedAvatarName = sourceName;
                _lastPickedAvatarMime = sourceMime;
            }
            await CropAndUploadCharacterAvatarAsync(sourceBytes, sourceName, sourceMime);
        }
        catch (Exception ex) { _status.Text = $"头像裁剪失败：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private async Task CropAndUploadCharacterAvatarAsync(byte[] sourceBytes, string fileName, string contentType)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is not null)
        {
            var crop = await AvatarCropDialog.ShowAsync(owner, "裁剪角色头像", sourceBytes, fileName, contentType);
            if (crop is null) return;

            _lastPickedAvatarBytes = sourceBytes;
            _lastPickedAvatarName = fileName;
            _lastPickedAvatarMime = contentType;

            await using var uploadStream = new MemoryStream(crop.ImageBytes);
            _avatarMediaId = (await _api.UploadAsync(uploadStream, crop.SuggestedFileName, crop.ContentType)).Id;
            _clearAvatar = false;
            _avatarPreview.Source = crop.PreviewBitmap;
            _avatarPreview.IsVisible = true;
            _avatarFallback.IsVisible = false;
            UpdateRecropAvatarButton();
            _status.Text = crop.WasCropped
                ? "已裁剪角色头像，点击「保存角色」后生效"
                : $"已选择原图作为角色头像：{fileName}，点击「保存角色」后生效";
            return;
        }

        await using var stream = new MemoryStream(sourceBytes);
        _avatarMediaId = (await _api.UploadAsync(stream, fileName, contentType)).Id;
        _clearAvatar = false;
        using var previewStream = new MemoryStream(sourceBytes);
        _avatarPreview.Source = new Bitmap(previewStream);
        _avatarPreview.IsVisible = true;
        _avatarFallback.IsVisible = false;
        UpdateRecropAvatarButton();
        _status.Text = $"已选择头像：{fileName}";
    }

    private void ClearAvatar()
    {
        _avatarMediaId = null;
        _lastPickedAvatarBytes = null;
        _clearAvatar = true;
        _avatarPreview.Source = null;
        _avatarPreview.IsVisible = false;
        _avatarFallback.IsVisible = true;
        UpdateRecropAvatarButton();
        _status.Text = "保存后移除头像";
    }

    private async Task SaveAsync(bool activate)
    {
        if (string.IsNullOrWhiteSpace(_name.Text) || string.IsNullOrWhiteSpace(_cardName.Text)) { _status.Text = "角色名称和卡片名称不能为空"; return; }
        if (_promptMode == CharacterPromptMode.Structured && string.IsNullOrWhiteSpace(_identity.Text)) { _status.Text = "结构化设定模式下「身份与背景」不能为空"; return; }
        if (_promptMode == CharacterPromptMode.Legacy && string.IsNullOrWhiteSpace(_legacyPrompt.Text)) { _status.Text = "完整提示词模式下「System Prompt」不能为空"; return; }

        var presets = _presetDialogues
            .Where(p => !string.IsNullOrWhiteSpace(p.User) || !string.IsNullOrWhiteSpace(p.Assistant))
            .Select(p => new CharacterPresetDialogue(p.User.Trim(), p.Assistant.Trim()))
            .ToArray();

        var request = new SaveCharacterRequest(
            _name.Text.Trim(),
            _cardName.Text?.Trim() ?? _name.Text.Trim(),
            _userName.Text?.Trim() ?? "你",
            _identity.Text?.Trim() ?? "",
            _personality.Text?.Trim() ?? "",
            _speech.Text?.Trim() ?? "",
            Lines(_rules.Text),
            Lines(_facts.Text),
            _selected?.InitialState ?? new RuntimeState(),
            _greeting.Text?.Trim() ?? "你好。",
            _promptMode,
            _legacyPrompt.Text?.Trim() ?? "",
            _avatarMediaId,
            _clearAvatar,
            _selected?.AvatarDisplay ?? new ImageDisplayPreferences())
        {
            Relationship = _relationship.Text?.Trim() ?? "",
            HobbiesAndHabits = _hobbiesAndHabits.Text?.Trim() ?? "",
            LegacyPresetDialogues = presets
        };

        try
        {
            var oldAvatar = _selected?.AvatarUrl;
            var saved = _selected is null ? await _api.CreateCharacterAsync(request) : await _api.UpdateCharacterAsync(_selected.Id, request);
            _bitmaps?.Invalidate(oldAvatar);
            _bitmaps?.Invalidate(saved.AvatarUrl);
            Changed = true;
            await ReloadAsync(saved.Id);
            var modeLabel = saved.PromptMode == CharacterPromptMode.Legacy ? "完整提示词模式" : "结构化设定模式";
            _status.Text = activate ? $"角色卡已保存并切换（当前生效：{modeLabel}）" : $"角色卡已保存（当前生效：{modeLabel}）";
            if (activate && (await _api.GetCharactersAsync()).FirstOrDefault(item => item.Id == saved.Id) is { } summary) CharacterActivated?.Invoke(summary);
        }
        catch (Exception ex) { _status.Text = $"保存失败：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private async Task RestorePresetAsync(bool resetIfExists)
    {
        try
        {
            var restored = await _api.RestorePresetCharacterAsync(resetIfExists);
            _bitmaps?.Invalidate($"/api/v1/characters/{restored.Id}/avatar");
            Changed = true;
            await ReloadAsync(restored.Id);
            await LoadCharacterAsync(restored.Id);
            _status.Text = resetIfExists
                ? $"已将内置角色「{restored.Name}」恢复为默认人设、预设对话与默认头像"
                : $"已立即补充内置预设角色「{restored.Name}」（内置结构化与完整预设对话双模式）";
        }
        catch (Exception ex) { _status.Text = $"无法补充预设角色：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private async Task ResetPresetAsync()
    {
        if (_selected is null || !string.Equals(_selected.Id, BuiltInPresetCharacterId, StringComparison.Ordinal)) return;
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            var choice = await PryMessengerConfirmDialog.ShowAsync(
                owner,
                "恢复预设默认",
                "将内置角色「普莱」恢复为默认设定？",
                "这会把当前角色卡的结构化设定、完整提示词、预设示例对话与默认头像恢复为软件内置版本，不会删除你的历史聊天记录。",
                [new("cancel", "取消"), new("reset", "恢复默认", Primary: true)],
                PryVisualTheme.Get("Accent").Color.ToString());
            if (choice != "reset") return;
        }
        await RestorePresetAsync(resetIfExists: true);
    }

    private async Task DeleteAsync()
    {
        if (_selected is null) { _status.Text = "请先选择一个角色"; return; }
        var deletedWasPreset = string.Equals(_selected.Id, BuiltInPresetCharacterId, StringComparison.Ordinal);
        try
        {
            await _api.DeleteCharacterAsync(_selected.Id);
            Changed = true;
            _selected = null;
            _resetPresetBtn.IsVisible = false;
            await ReloadAsync();
            _status.Text = deletedWasPreset
                ? "已删除内置预设角色「普莱」，随时可点击左侧「+ 立即补充预设角色」重新找回。"
                : "角色已删除";
        }
        catch (Exception ex) { _status.Text = $"无法删除：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private static IReadOnlyList<string> Lines(string? value) => (value ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        _ => "image/jpeg"
    };

    private ListBoxItem CreateCharacterItem(CharacterSummaryResponse item)
    {
        var avatar = PryUi.AvatarCircle(item.Name, 40, out var img, out var fb);
        if (!string.IsNullOrWhiteSpace(item.AvatarUrl)) _ = LoadListAvatarAsync(img, fb, item.AvatarUrl);

        var modeTagText = new TextBlock
        {
            Text = item.PromptMode == CharacterPromptMode.Legacy ? "完整提示词" : "结构化",
            FontSize = 10.5,
            FontWeight = FontWeight.Medium,
            Foreground = PryVisualTheme.Get("BadgeText")
        };
        var modeTag = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 1.5),
            Background = PryVisualTheme.Get("BadgeSurface"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = modeTagText
        };

        var nameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        nameRow.Children.Add(new TextBlock { Text = item.Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(modeTag, 1);
        nameRow.Children.Add(modeTag);

        var info = new StackPanel
        {
            Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                nameRow,
                new TextBlock { Text = item.CardName, FontSize = 12, Foreground = PryVisualTheme.Get("Muted"), TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, Margin = new Thickness(10, 8), Children = { avatar, info } };
        Grid.SetColumn(info, 1);
        var row = new ListBoxItem { Tag = item, Padding = new Thickness(0), Margin = new Thickness(0, 2), Content = layout };
        var chat = new MenuItem { Header = "与她开始新对话" }; chat.Click += (_, _) => CharacterActivated?.Invoke(item);
        var edit = new MenuItem { Header = "编辑角色" }; edit.Click += async (_, _) => { _list.SelectedItem = row; await LoadCharacterAsync(item.Id); };
        var remove = new MenuItem { Header = "删除角色", Foreground = PryVisualTheme.Get("Error") }; remove.Click += async (_, _) => { await LoadCharacterAsync(item.Id); await DeleteAsync(); };
        row.ContextMenu = new ContextMenu { ItemsSource = new[] { chat, edit, remove } };
        row.AddHandler(PointerPressedEvent, (_, args) => { if (args.GetCurrentPoint(row).Properties.IsRightButtonPressed) { args.Handled = true; row.ContextMenu.Open(row); } }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        return row;
    }

    private async Task LoadListAvatarAsync(Image image, TextBlock fallback, string url)
    {
        Bitmap? bmp = null;
        if (_bitmaps is not null) bmp = await _bitmaps.GetAsync(url);
        else { try { var content = await _api.DownloadAsync(url); bmp = new Bitmap(new MemoryStream(content.Bytes)); } catch { } }
        if (bmp is null) return;
        await Dispatcher.UIThread.InvokeAsync(() => { image.Source = bmp; image.IsVisible = true; fallback.IsVisible = false; });
    }

    private async Task LoadAvatarAsync(string url)
    {
        Bitmap? bmp = null;
        if (_bitmaps is not null) bmp = await _bitmaps.GetAsync(url);
        else { try { var content = await _api.DownloadAsync(url); bmp = new Bitmap(new MemoryStream(content.Bytes)); } catch { } }
        if (bmp is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _avatarPreview.Source = bmp;
            _avatarPreview.IsVisible = true;
            _avatarFallback.IsVisible = false;
            UpdateRecropAvatarButton();
        });
    }
}
