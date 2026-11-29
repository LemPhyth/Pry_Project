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

namespace Pry.App;

internal sealed class PryMessengerCharacterWindow : UserControl
{
    private readonly PryBackendClient _api;
    private readonly UiBitmapCache? _bitmaps;
    private readonly List<CharacterSummaryResponse> _allCharacters = [];
    private readonly TextBox _rosterSearch = new() { Watermark = "搜索角色…", FontSize = 13, MinHeight = 32 };
    private readonly ListBox _list = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly TextBox _name = Field("角色名称");
    private readonly TextBox _cardName = Field("卡片名称");
    private readonly TextBox _userName = Field("角色对你的称呼");
    private readonly TextBox _identity = Area("身份设定");
    private readonly TextBox _personality = Area("性格设定");
    private readonly TextBox _speech = Area("说话风格");
    private readonly TextBox _greeting = Area("初次问候");
    private readonly TextBox _rules = Area("行为规则，每行一条");
    private readonly TextBox _facts = Area("世界设定，每行一条");
    private readonly TextBox _legacyPrompt = Area("完整 System Prompt（原样作为角色设定）", 260, 32000);
    private readonly StackPanel _structuredPanel = new() { Spacing = 12 };
    private readonly StackPanel _legacyPanel = new() { Spacing = 12, IsVisible = false };
    private readonly StackPanel _basicTabBody = new() { Spacing = 16 };
    private readonly StackPanel _interactionTabBody = new() { Spacing = 16, IsVisible = false };
    private readonly StackPanel _continuityTabBody = new() { Spacing = 16, IsVisible = false };
    private readonly Button _basicTabBtn;
    private readonly Button _interactionTabBtn;
    private readonly Button _continuityTabBtn;
    private readonly Button _structuredBtn;
    private readonly Button _legacyBtn;
    private readonly TextBlock _status = new() { Foreground = PryVisualTheme.Get("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    private readonly Image _avatarPreview = new() { Width = 72, Height = 72, Stretch = Stretch.UniformToFill, IsVisible = false };
    private readonly TextBlock _avatarFallback = new() { Text = "P", FontSize = 26, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _bannerTitle = new() { Text = "选择或新建角色", FontSize = 19, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _bannerSubtitle = new() { Text = "在这里定义你希望相伴的角色形象与性格。", FontSize = 12.5, Foreground = PryVisualTheme.Get("Muted") };
    private CharacterResponse? _selected;
    private string? _avatarMediaId;
    private bool _clearAvatar;
    private CharacterPromptMode _promptMode = CharacterPromptMode.Structured;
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
        RenderOptions.SetBitmapInterpolationMode(_avatarPreview, BitmapInterpolationMode.MediumQuality);

        var add = MakeButton("+ 新建角色", NewCharacter, primary: true);
        add.CornerRadius = new CornerRadius(16);
        var chooseAvatar = MakeButton("选择头像", ChooseAvatarAsync);
        var clearAvatar = MakeButton("移除头像", ClearAvatar);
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
                RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
                RowSpacing = 10,
                Margin = new Thickness(16, 16, 16, 14),
                Children =
                {
                    leftHeader,
                    _rosterSearch,
                    _list,
                    PryUi.Hint("双击角色可直接发起新对话，右键可编辑或删除。")
                }
            }
        };
        var leftGrid = (Grid)left.Child;
        Grid.SetRow(_rosterSearch, 1);
        Grid.SetRow(_list, 2);
        Grid.SetRow(leftGrid.Children[3], 3);

        // Prompt mode segmented pills
        _structuredBtn = MakeButton("结构化设定", () => SetPromptMode(CharacterPromptMode.Structured));
        _legacyBtn = MakeButton("完整提示词", () => SetPromptMode(CharacterPromptMode.Legacy));

        _structuredPanel.Children.Add(PryUi.Field("角色对你的称呼", _userName));
        _structuredPanel.Children.Add(PryUi.Field("身份与背景", _identity));
        _structuredPanel.Children.Add(PryUi.Field("性格特征", _personality));
        _structuredPanel.Children.Add(PryUi.Field("说话方式", _speech));
        _structuredPanel.Children.Add(PryUi.Field("行为边界（每行一条）", _rules));
        _structuredPanel.Children.Add(PryUi.Field("世界设定（每行一条）", _facts));

        _legacyPanel.Children.Add(PryUi.SubHeading("完整 System Prompt"));
        _legacyPanel.Children.Add(PryUi.Hint("内容原样作为角色设定；应用只追加记忆、当前状态和回复格式要求。"));
        _legacyPanel.Children.Add(_legacyPrompt);

        // Hero Banner Card
        var avatarBox = new Border
        {
            Width = 74, Height = 74, CornerRadius = new CornerRadius(37),
            Background = PryVisualTheme.Get("Selection"),
            BorderBrush = PryVisualTheme.Get("Border"), BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = new Grid { Children = { _avatarFallback, _avatarPreview } }
        };
        var bannerInfo = new StackPanel
        {
            Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                _bannerTitle, _bannerSubtitle,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { chooseAvatar, clearAvatar } }
            }
        };
        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 18, Children = { avatarBox, bannerInfo } };
        Grid.SetColumn(bannerInfo, 1);

        // Three dedicated tabs: Basic Profile | Interaction & Poke Tables | Narrative Continuity Page!
        _basicTabBtn = MakeButton("基本人设", () => SwitchProfileTab(0));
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
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _structuredBtn, _legacyBtn } },
                _structuredPanel,
                _legacyPanel,
                PryUi.Field("初次问候", _greeting)
            }
        });
        _basicTabBody.Children.Add(basicCard);

        _interactionTabBody.Children.Add(_interactionHost);
        _continuityTabBody.Children.Add(_continuityHost);

        var form = new StackPanel
        {
            Spacing = 16, Margin = new Thickness(26, 20, 26, 30), MaxWidth = 920, HorizontalAlignment = HorizontalAlignment.Stretch,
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

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("286,*"), Children = { left, right } };
        Grid.SetColumn(right, 1);
        Content = root;
        SwitchProfileTab(0);
        SetPromptMode(CharacterPromptMode.Structured);
        AttachedToVisualTree += async (_, _) => await ReloadAsync();
    }

    public bool Changed { get; private set; }
    public event Action? CloseRequested;
    public event Action<CharacterSummaryResponse>? CharacterActivated;

    private static TextBox Field(string watermark) => new() { Watermark = watermark, MaxLength = 200 };
    private static TextBox Area(string watermark, int minHeight = 68, int maxLength = 4000) => new() { Watermark = watermark, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = minHeight, MaxLength = maxLength };
    private static Button MakeButton(string text, Action action, bool primary = false) { var b = new Button { Content = text }; if (primary) b.Classes.Add("primary"); b.Click += (_, _) => action(); return b; }
    private static Button MakeButton(string text, Func<Task> action, bool primary = false) { var b = new Button { Content = text }; if (primary) b.Classes.Add("primary"); b.Click += async (_, _) => await action(); return b; }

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
        catch (Exception ex) { _status.Text = $"角色读取失败：{ex.Message}"; }
    }

    private void RenderRoster(string? selectId)
    {
        var query = _rosterSearch.Text?.Trim();
        var visible = string.IsNullOrWhiteSpace(query)
            ? _allCharacters
            : _allCharacters.Where(x => x.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) || x.CardName.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        _list.ItemsSource = visible.Select(CreateCharacterItem).ToArray();
        _list.SelectedItem = _list.Items.Cast<ListBoxItem>().FirstOrDefault(item => (item.Tag as CharacterSummaryResponse)?.Id == selectId)
                             ?? _list.Items.Cast<ListBoxItem>().FirstOrDefault();
    }

    private async Task LoadCharacterAsync(string id)
    {
        try
        {
            _selected = await _api.GetCharacterAsync(id); _avatarMediaId = null; _clearAvatar = false;
            _bannerTitle.Text = _selected.Name;
            _bannerSubtitle.Text = string.IsNullOrWhiteSpace(_selected.CardName) ? "角色资料卡" : _selected.CardName;
            _avatarFallback.Text = string.IsNullOrWhiteSpace(_selected.Name) ? "P" : _selected.Name.Trim()[0].ToString();
            _interactionHost.Content = new InteractionProfilePanel(_api, id);
            _continuityHost.Content = _narrator ? new NarrativeContinuityPanel(_api, id) : null;
            _name.Text = _selected.Name; _cardName.Text = _selected.CardName; _userName.Text = _selected.UserName;
            _identity.Text = _selected.Identity; _personality.Text = _selected.Personality; _speech.Text = _selected.SpeechStyle;
            _greeting.Text = _selected.Greeting; _rules.Text = string.Join(Environment.NewLine, _selected.BehavioralRules); _facts.Text = string.Join(Environment.NewLine, _selected.WorldFacts);
            _legacyPrompt.Text = _selected.LegacySystemPrompt; SetPromptMode(_selected.PromptMode);
            _avatarPreview.Source = null; _avatarPreview.IsVisible = false; _avatarFallback.IsVisible = true;
            if (!string.IsNullOrWhiteSpace(_selected.AvatarUrl)) _ = LoadAvatarAsync(_selected.AvatarUrl);
            _status.Text = _selected.PromptMode == CharacterPromptMode.Legacy ? "完整提示词模式：原样保存角色设定" : "结构化模式：各字段由后端组合为角色提示词";
        }
        catch (Exception ex) { _status.Text = $"角色读取失败：{ex.Message}"; }
    }

    private void NewCharacter()
    {
        _selected = null; _avatarMediaId = null; _clearAvatar = false; _list.SelectedItem = null;
        _bannerTitle.Text = "新建角色";
        _bannerSubtitle.Text = "填写名称与性格设定后即可保存并开始陪伴聊天。";
        _avatarFallback.Text = "+"; _avatarFallback.IsVisible = true;
        _interactionHost.Content = PryUi.Section(PryUi.Hint("先保存角色，再配置互动动作。"));
        _continuityHost.Content = _narrator ? PryUi.Section(PryUi.Hint("先保存角色，再查看或修订该角色的新叙事近况。")) : null;
        foreach (var box in new[] { _name, _cardName, _identity, _personality, _speech, _greeting, _rules, _facts, _legacyPrompt }) box.Text = "";
        _avatarPreview.Source = null; _avatarPreview.IsVisible = false; SetPromptMode(CharacterPromptMode.Structured);
        _userName.Text = "你"; SwitchProfileTab(0); _status.Text = "正在创建新的角色卡"; _name.Focus();
    }

    private async Task ChooseAvatarAsync()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider; if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择角色头像", AllowMultiple = false, FileTypeFilter = new[] { FilePickerFileTypes.ImageAll } });
        var file = files.FirstOrDefault(); var path = file?.TryGetLocalPath(); if (file is null || path is null) return;
        try
        {
            await using var stream = File.OpenRead(path);
            _avatarMediaId = (await _api.UploadAsync(stream, file.Name, Mime(path))).Id;
            _clearAvatar = false;
            _avatarPreview.Source = new Bitmap(path);
            _avatarPreview.IsVisible = true;
            _avatarFallback.IsVisible = false;
            _status.Text = $"已选择头像：{file.Name}";
        }
        catch (Exception ex) { _status.Text = $"头像上传失败：{ex.Message}"; }
    }

    private void ClearAvatar() { _avatarMediaId = null; _clearAvatar = true; _avatarPreview.Source = null; _avatarPreview.IsVisible = false; _avatarFallback.IsVisible = true; _status.Text = "保存后移除头像"; }

    private void SetPromptMode(CharacterPromptMode mode)
    {
        _promptMode = mode;
        _structuredPanel.IsVisible = mode == CharacterPromptMode.Structured;
        _legacyPanel.IsVisible = mode == CharacterPromptMode.Legacy;
        _structuredBtn.Classes.Set("primary", mode == CharacterPromptMode.Structured);
        _legacyBtn.Classes.Set("primary", mode == CharacterPromptMode.Legacy);
    }

    private async Task SaveAsync(bool activate)
    {
        if (string.IsNullOrWhiteSpace(_name.Text) || string.IsNullOrWhiteSpace(_cardName.Text)) { _status.Text = "角色名称和卡片名称不能为空"; return; }
        if (_promptMode == CharacterPromptMode.Structured && string.IsNullOrWhiteSpace(_identity.Text)) { _status.Text = "结构化模式下身份设定不能为空"; return; }
        if (_promptMode == CharacterPromptMode.Legacy && string.IsNullOrWhiteSpace(_legacyPrompt.Text)) { _status.Text = "Legacy 模式下完整 System Prompt 不能为空"; return; }
        var request = new SaveCharacterRequest(_name.Text.Trim(), _cardName.Text?.Trim() ?? _name.Text.Trim(), _userName.Text?.Trim() ?? "你",
            _identity.Text?.Trim() ?? "", _personality.Text?.Trim() ?? "", _speech.Text?.Trim() ?? "", Lines(_rules.Text), Lines(_facts.Text), _selected?.InitialState ?? new RuntimeState(),
            _greeting.Text?.Trim() ?? "你好。", _promptMode, _legacyPrompt.Text?.Trim() ?? "", _avatarMediaId, _clearAvatar, _selected?.AvatarDisplay ?? new ImageDisplayPreferences());
        try
        {
            var oldAvatar = _selected?.AvatarUrl;
            var saved = _selected is null ? await _api.CreateCharacterAsync(request) : await _api.UpdateCharacterAsync(_selected.Id, request);
            _bitmaps?.Invalidate(oldAvatar);
            Changed = true; await ReloadAsync(saved.Id); _status.Text = activate ? "角色卡已保存并切换" : "角色卡已保存";
            if (activate && (await _api.GetCharactersAsync()).FirstOrDefault(item => item.Id == saved.Id) is { } summary) CharacterActivated?.Invoke(summary);
        }
        catch (Exception ex) { _status.Text = $"保存失败：{ex.Message}"; }
    }

    private async Task DeleteAsync()
    {
        if (_selected is null) { _status.Text = "请先选择一个角色"; return; }
        try { await _api.DeleteCharacterAsync(_selected.Id); Changed = true; _selected = null; await ReloadAsync(); _status.Text = "角色已删除"; }
        catch (Exception ex) { _status.Text = $"无法删除：{ex.Message}"; }
    }

    private static IReadOnlyList<string> Lines(string? value) => (value ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };

    private ListBoxItem CreateCharacterItem(CharacterSummaryResponse item)
    {
        var avatar = PryUi.AvatarCircle(item.Name, 40, out var img, out var fb);
        if (!string.IsNullOrWhiteSpace(item.AvatarUrl)) _ = LoadListAvatarAsync(img, fb, item.AvatarUrl);
        var info = new StackPanel
        {
            Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = item.Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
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
        await Dispatcher.UIThread.InvokeAsync(() => { _avatarPreview.Source = bmp; _avatarPreview.IsVisible = true; _avatarFallback.IsVisible = false; });
    }
}
