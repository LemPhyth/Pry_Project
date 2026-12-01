using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Expression;
using Pry.Core.Models;

namespace Pry.App;

internal sealed class PryMessengerStickerWindow : UserControl
{
    private sealed record StickerRoleOption(string Value, string Label, string Explanation)
    {
        public override string ToString() => Label;
    }

    private static readonly StickerRoleOption[] RoleOptions =
    [
        new("reaction", "情绪回应（默认 · 最常用）", "对话中自然附带表达当下情绪，比如开心、害羞、吐槽或安慰。"),
        new("backchannel", "倾听附和 / 点头回应", "当你还在连续打字或倾诉时，角色轻发这张图表示「我在认真听」。"),
        new("topic", "接话延展 / 抛新话题", "用来自然接住话头、缓和气氛，或顺势带出轻松的新话题。")
    ];

    private enum StickerTileDensity { Small, Medium, Large }

    private readonly PryBackendClient _api;
    private readonly UiBitmapCache? _bitmaps;
    private readonly string? _initialSelectStickerId;
    private readonly List<StickerResponse> _allStickers = [];
    private StickerPacksResponse _packs = new([], []);
    private readonly Dictionary<string, Border> _tileMap = new(StringComparer.Ordinal);

    private readonly TextBox _searchBox = new() { Watermark = "搜索表情名称、标签页或情绪标签…", MinHeight = 32, FontSize = 13 };
    private readonly WrapPanel _packTabsPanel = new() { Orientation = Orientation.Horizontal };
    private readonly WrapPanel _galleryWrap = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _galleryEmpty = new()
    {
        Text = "当前标签页下还没有表情，可点击上方「+ 导入表情」或右键标签页直接导入。",
        Foreground = PryVisualTheme.Get("Muted"),
        FontSize = 13,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(24),
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false
    };
    private readonly TextBlock _attributionText = new()
    {
        Text = "默认普莱表情使用 EmoteLab 及其内置资源制作（非原创美术，禁止提取再分发或用于生成式 AI 训练）；发送表情时仅向模型传递文字标签，不发送图片。",
        Foreground = PryVisualTheme.Get("Muted"),
        FontSize = 11.5,
        LineHeight = 16.5,
        TextWrapping = TextWrapping.Wrap
    };

    // Inline editor bar for creating / renaming custom tabs & renaming stickers
    private readonly Border _inlinePromptBar;
    private readonly TextBlock _inlinePromptTitle = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _inlinePromptBox = new() { MinHeight = 30, Height = 30, FontSize = 12.5, MaxLength = 40, Padding = new Thickness(8, 4) };
    private readonly Button _inlinePromptConfirm;
    private Func<string, Task>? _inlinePromptAction;

    private readonly Button _importUserBtn;
    private readonly Button _importBuiltInBtn;
    private readonly Button _openBuiltInDirBtn;
    private readonly Button _rescanBtn;
    private BuiltInStickersInfoResponse? _builtInInfo;
    private readonly Button _sizeSmallBtn;
    private readonly Button _sizeMediumBtn;
    private readonly Button _sizeLargeBtn;
    private readonly CheckBox _showLabelsBox = new() { Content = "显示名称", IsChecked = true, FontSize = 12 };

    private readonly Image _previewImage = new() { Width = 120, Height = 120, Stretch = Stretch.Uniform, IsVisible = false };
    private readonly TextBlock _previewEmpty = new()
    {
        Text = "点选左侧缩略图查看与编辑",
        FontSize = 12.5,
        Foreground = PryVisualTheme.Get("Muted"),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center
    };
    private readonly TextBlock _sourceBadgeText = new() { FontSize = 11.5, FontWeight = FontWeight.SemiBold };
    private readonly Border _sourceBadge;
    private readonly TextBlock _animatedBadgeText = new() { Text = "GIF 动图", FontSize = 11, FontWeight = FontWeight.SemiBold };
    private readonly Border _animatedBadge;
    private readonly TextBlock _readOnlyHint = new()
    {
        Text = "角色内置表情为只读展示（仅同名角色可自动发送）；自定义表情可自由分标签页管理、编辑名称、动图画面描述与情绪标签。",
        FontSize = 12,
        Foreground = PryVisualTheme.Get("Muted"),
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false
    };
    private readonly TextBox _name = new() { Watermark = "表情名称", MaxLength = 80 };
    private readonly ComboBox _packSelector = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Border _packFieldHost;
    private readonly TextBox _motionDescription = new()
    {
        Watermark = "GIF 动图请描述连续画面与动作变化（而非静止单帧），例如：从角落突然探出头挥手冒泡打招呼…",
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 64,
        MaxHeight = 104,
        MaxLength = 300
    };
    private readonly Button _aiDescribeMotionBtn;
    private readonly Border _motionFieldHost;
    private readonly TextBox _emotions = new() { Watermark = "例如：开心, 害羞, 摸头（逗号分隔）" };
    private readonly ComboBox _role = new() { ItemsSource = RoleOptions, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _roleExplanation = new()
    {
        FontSize = 12,
        Foreground = PryVisualTheme.Get("Muted"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18
    };
    private readonly CheckBox _backchannel = new() { Content = "允许作为倾听反馈（默认开启）", IsChecked = true };
    private readonly TextBlock _status = new() { Foreground = PryVisualTheme.Get("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    private readonly Button _saveBtn;
    private readonly Button _deleteBtn;

    private string _activeTabKey = "all";
    private StickerTileDensity _density = StickerTileDensity.Medium;
    private StickerResponse? _selected;
    private long _previewLoadRevision;

    public PryMessengerStickerWindow(PryBackendClient api) : this(api, null, null) { }

    public PryMessengerStickerWindow(PryBackendClient api, UiBitmapCache? bitmaps, string? initialSelectStickerId = null)
    {
        _api = api;
        _bitmaps = bitmaps;
        _initialSelectStickerId = initialSelectStickerId;
        Background = PryVisualTheme.Get("Canvas");
        RenderOptions.SetBitmapInterpolationMode(_previewImage, BitmapInterpolationMode.MediumQuality);

        _importUserBtn = MakeButton("+ 导入表情", () => ImportAsync(asBuiltIn: false, targetPack: ActiveUserPackOrDefault()), primary: true);
        _importUserBtn.CornerRadius = new CornerRadius(15);
        _importBuiltInBtn = MakeButton("+ 导入到内置", () => ImportAsync(asBuiltIn: true, targetPack: ActiveBuiltInPackOrDefault()));
        _importBuiltInBtn.CornerRadius = new CornerRadius(15);
        _openBuiltInDirBtn = MakeButton("打开内置目录", OpenBuiltInDirectory);
        _rescanBtn = MakeButton("重新扫描", RescanAsync);
        _saveBtn = MakeButton("保存更改", SaveAsync, primary: true);
        _saveBtn.CornerRadius = new CornerRadius(15);
        _deleteBtn = MakeButton("删除", DeleteAsync);
        _deleteBtn.Classes.Add("danger");
        var closeBtn = MakeButton("完成", () => CloseRequested?.Invoke());

        // Inline prompt strip for creating/renaming tabs & renaming stickers
        _inlinePromptConfirm = MakeButton("确定", SubmitInlinePromptAsync, primary: true);
        _inlinePromptConfirm.Height = 30; _inlinePromptConfirm.MinHeight = 30;
        _inlinePromptConfirm.Padding = new Thickness(12, 0);
        _inlinePromptConfirm.CornerRadius = new CornerRadius(8);
        var inlineCancel = MakeButton("取消", HideInlinePrompt);
        inlineCancel.Height = 30; inlineCancel.MinHeight = 30;
        inlineCancel.Padding = new Thickness(10, 0);
        inlineCancel.CornerRadius = new CornerRadius(8);
        _inlinePromptBox.KeyDown += async (_, args) =>
        {
            if (args.Key == Key.Enter) { args.Handled = true; await SubmitInlinePromptAsync(); }
            else if (args.Key == Key.Escape) { args.Handled = true; HideInlinePrompt(); }
        };
        var promptGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        promptGrid.Children.Add(_inlinePromptTitle);
        Grid.SetColumn(_inlinePromptBox, 1); promptGrid.Children.Add(_inlinePromptBox);
        Grid.SetColumn(_inlinePromptConfirm, 2); promptGrid.Children.Add(_inlinePromptConfirm);
        Grid.SetColumn(inlineCancel, 3); promptGrid.Children.Add(inlineCancel);
        _inlinePromptBar = new Border
        {
            IsVisible = false,
            Padding = new Thickness(10, 7),
            CornerRadius = new CornerRadius(10),
            Background = PryVisualTheme.Get("Card"),
            BorderBrush = PryVisualTheme.Get("Accent"),
            BorderThickness = new Thickness(1),
            Child = promptGrid
        };

        _sizeSmallBtn = MakeChip("小图", () => SetDensity(StickerTileDensity.Small));
        _sizeMediumBtn = MakeChip("中图", () => SetDensity(StickerTileDensity.Medium));
        _sizeLargeBtn = MakeChip("大图", () => SetDensity(StickerTileDensity.Large));
        _showLabelsBox.IsCheckedChanged += (_, _) => RenderGallery();
        _searchBox.TextChanged += (_, _) => RenderGallery();

        var importActions = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in new Control[] { _openBuiltInDirBtn, _rescanBtn, _importBuiltInBtn, _importUserBtn })
        {
            b.Margin = new Thickness(6, 0, 0, 4);
            importActions.Children.Add(b);
        }

        var headerTop = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        PryUi.Heading("表情库"),
                        PryUi.Hint("内置角色表情按角色名隔离（同名角色才能使用）；右键自定义标签页或表情可快速重命名、移动与删除")
                    }
                },
                importActions
            }
        };
        Grid.SetColumn(importActions, 1);

        var viewBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _sizeSmallBtn, _sizeMediumBtn, _sizeLargeBtn, _showLabelsBox }
        };

        var controlsRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children = { _packTabsPanel, viewBar }
        };
        Grid.SetColumn(viewBar, 1);

        var galleryScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Grid { Children = { _galleryWrap, _galleryEmpty } }
        };

        var attributionBar = new Border
        {
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(10),
            Background = PryVisualTheme.Get("Card"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(1),
            Child = _attributionText
        };

        var leftGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto"),
            RowSpacing = 10,
            Margin = new Thickness(20, 18, 16, 16)
        };
        leftGrid.Children.Add(headerTop);
        Grid.SetRow(_searchBox, 1); leftGrid.Children.Add(_searchBox);
        Grid.SetRow(controlsRow, 2); leftGrid.Children.Add(controlsRow);
        Grid.SetRow(_inlinePromptBar, 3); leftGrid.Children.Add(_inlinePromptBar);
        Grid.SetRow(galleryScroll, 4); leftGrid.Children.Add(galleryScroll);
        Grid.SetRow(attributionBar, 5); leftGrid.Children.Add(attributionBar);

        var leftPane = new Border
        {
            Background = PryVisualTheme.Get("Sidebar"),
            Child = leftGrid
        };

        var splitter = new GridSplitter
        {
            Width = 6,
            ResizeDirection = GridResizeDirection.Columns,
            Background = PryVisualTheme.Get("Border")
        };

        // Right Inspector Panel
        _sourceBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3),
            Background = PryVisualTheme.Get("BadgeSurface"),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsVisible = false,
            Child = _sourceBadgeText
        };
        _sourceBadgeText.Foreground = PryVisualTheme.Get("BadgeText");

        _animatedBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 3),
            Background = PryVisualTheme.Get("Accent"),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsVisible = false,
            Child = _animatedBadgeText
        };
        _animatedBadgeText.Foreground = PryVisualTheme.Get("AccentText");

        var badgeRow = new WrapPanel { Orientation = Orientation.Horizontal };
        _sourceBadge.Margin = new Thickness(0, 0, 6, 4);
        _animatedBadge.Margin = new Thickness(0, 0, 0, 4);
        badgeRow.Children.Add(_sourceBadge);
        badgeRow.Children.Add(_animatedBadge);

        var previewHost = new Border
        {
            Width = 136,
            Height = 136,
            CornerRadius = new CornerRadius(16),
            Background = PryVisualTheme.Get("Sidebar"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(1),
            Child = new Grid { Children = { _previewEmpty, _previewImage } }
        };

        var previewHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            Children =
            {
                previewHost,
                new StackPanel
                {
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    MaxWidth = 220,
                    Children = { PryUi.Heading("表情详情"), badgeRow, _readOnlyHint }
                }
            }
        };

        _packFieldHost = new Border
        {
            Child = PryUi.Field("所属自定义标签页", _packSelector)
        };

        _aiDescribeMotionBtn = MakeButton("✦ AI 识别动图画面", DescribeSelectedMotionAsync);
        _aiDescribeMotionBtn.Height = 26;
        _aiDescribeMotionBtn.MinHeight = 26;
        _aiDescribeMotionBtn.Padding = new Thickness(10, 0);
        _aiDescribeMotionBtn.CornerRadius = new CornerRadius(12);
        _aiDescribeMotionBtn.FontSize = 11.5;
        ToolTip.SetTip(_aiDescribeMotionBtn, "抽取动图时间顺序关键帧连环画，由视觉模型自动描述连续动作变化");

        var motionHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = "动图画面与动作描述",
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                },
                _aiDescribeMotionBtn
            }
        };
        Grid.SetColumn(_aiDescribeMotionBtn, 1);

        _motionFieldHost = new Border
        {
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    motionHeader,
                    _motionDescription,
                    PryUi.Hint("GIF 是连续动画，发送给 AI 时仅传文字描述，不传像素；写清连续动作过程能让角色真正看懂这个动图。")
                }
            }
        };

        _role.SelectionChanged += (_, _) => UpdateRoleExplanation();
        _role.SelectedIndex = 0;
        UpdateRoleExplanation();

        var aiUsageOptions = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                PryUi.Field("AI 自动发图倾向", _role),
                _roleExplanation,
                PryUi.Divider(),
                _backchannel,
                PryUi.Hint("开启后，当你连续打字停顿或等待较久时，角色可以优先发这张图作为轻声回应（新导入默认开启）。")
            }
        };

        var moreSettingsExpander = new Expander
        {
            Header = "更多 AI 使用与触发设置",
            IsExpanded = true,
            Content = PryUi.InsetCard(aiUsageOptions)
        };

        var form = new StackPanel
        {
            Margin = new Thickness(20, 18, 22, 24),
            Spacing = 14,
            Children =
            {
                PryUi.Section(new StackPanel
                {
                    Spacing = 14,
                    Children =
                    {
                        previewHeader,
                        PryUi.Field("名称", _name),
                        _packFieldHost,
                        _motionFieldHost,
                        PryUi.Field("情绪与关键词标签", _emotions),
                        PryUi.Hint("多个标签用逗号分隔，角色会结合当前语气挑选最贴切的标签发图。"),
                        moreSettingsExpander
                    }
                })
            }
        };

        var actions = PryUi.Actions(_deleteBtn, _saveBtn, closeBtn);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = PryUi.Footer(new StackPanel { Spacing = 8, Children = { _status, actions } });
        var rightPane = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { new ScrollViewer { Content = form }, footer }
        };
        Grid.SetRow(footer, 1);

        var root = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(1.75, GridUnitType.Star) { MinWidth = 340 },
                new ColumnDefinition(6, GridUnitType.Pixel),
                new ColumnDefinition(1.0, GridUnitType.Star) { MinWidth = 310 }
            }
        };
        root.Children.Add(leftPane);
        Grid.SetColumn(splitter, 1); root.Children.Add(splitter);
        Grid.SetColumn(rightPane, 2); root.Children.Add(rightPane);

        Content = root;
        SyncToolbarStates();
        UpdateEditability();
        AttachedToVisualTree += async (_, _) => await ReloadAsync(_initialSelectStickerId);
    }

    public bool Changed { get; private set; }
    public event Action? CloseRequested;

    private static string ResolvePack(StickerResponse s) =>
        StickerCatalog.NormalizePackName(s.Pack, s.Source);

    private string ActiveUserPackOrDefault() =>
        _activeTabKey.StartsWith("user:", StringComparison.Ordinal)
            ? _activeTabKey[5..]
            : (_packs.UserPacks.FirstOrDefault()?.Name ?? StickerCatalog.DefaultUserPackName);

    private string ActiveBuiltInPackOrDefault() =>
        _activeTabKey.StartsWith("builtin:", StringComparison.Ordinal)
            ? _activeTabKey[8..]
            : (_packs.BuiltInPacks.FirstOrDefault()?.Name ?? StickerCatalog.DefaultBuiltInPackName);

    private static Button MakeButton(string text, Action action)
    {
        var b = new Button { Content = text };
        b.Click += (_, _) => action();
        return b;
    }

    private static Button MakeButton(string text, Func<Task> action, bool primary = false)
    {
        var b = new Button { Content = text };
        if (primary) b.Classes.Add("primary");
        b.Click += async (_, _) => await action();
        return b;
    }

    private static Button MakeChip(string text, Action action)
    {
        var b = new Button
        {
            Content = text,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(11, 0),
            CornerRadius = new CornerRadius(14),
            FontSize = 12
        };
        b.Click += (_, _) => action();
        return b;
    }

    private void ShowInlinePrompt(string title, string initial, string watermark, Func<string, Task> action)
    {
        _inlinePromptTitle.Text = title;
        _inlinePromptBox.Text = initial;
        _inlinePromptBox.Watermark = watermark;
        _inlinePromptAction = action;
        _inlinePromptBar.IsVisible = true;
        Dispatcher.UIThread.Post(() => { _inlinePromptBox.Focus(); _inlinePromptBox.SelectAll(); }, DispatcherPriority.Input);
    }

    private void HideInlinePrompt()
    {
        _inlinePromptBar.IsVisible = false;
        _inlinePromptAction = null;
    }

    private async Task SubmitInlinePromptAsync()
    {
        var action = _inlinePromptAction;
        var value = _inlinePromptBox.Text?.Trim() ?? "";
        if (action is null) return;
        if (string.IsNullOrWhiteSpace(value)) { _status.Text = "名称不能为空"; return; }
        _inlinePromptConfirm.IsEnabled = false;
        try
        {
            await action(value);
            HideInlinePrompt();
        }
        catch (Exception ex) { _status.Text = $"操作失败：{PryErrorPresenter.Describe(ex).Headline}"; }
        finally { _inlinePromptConfirm.IsEnabled = true; }
    }

    private void SetActiveTab(string key)
    {
        _activeTabKey = key;
        HideInlinePrompt();
        RenderPackTabs();
        RenderGallery();
        UpdateImportButtonLabel();
    }

    private void UpdateImportButtonLabel()
    {
        _importUserBtn.Content = _activeTabKey.StartsWith("user:", StringComparison.Ordinal)
            ? $"+ 导入到「{_activeTabKey[5..]}」"
            : "+ 导入自定义表情";
    }

    private void SetDensity(StickerTileDensity density)
    {
        _density = density;
        SyncToolbarStates();
        RenderGallery();
    }

    private void SyncToolbarStates()
    {
        _sizeSmallBtn.Classes.Set("primary", _density == StickerTileDensity.Small);
        _sizeMediumBtn.Classes.Set("primary", _density == StickerTileDensity.Medium);
        _sizeLargeBtn.Classes.Set("primary", _density == StickerTileDensity.Large);
    }

    private void UpdateRoleExplanation()
    {
        var opt = _role.SelectedItem as StickerRoleOption ?? RoleOptions[0];
        _roleExplanation.Text = opt.Explanation;
    }

    private async Task ReloadAsync(string? selectId = null)
    {
        try
        {
            try
            {
                _builtInInfo = await _api.GetBuiltInStickersInfoAsync();
                _importBuiltInBtn.IsEnabled = _builtInInfo.IsWritable;
                _openBuiltInDirBtn.IsEnabled = !string.IsNullOrWhiteSpace(_builtInInfo.Directory);
                _attributionText.Text = _builtInInfo.BuiltInCount > 0
                    ? _builtInInfo.AttributionNotice
                    : $"内置表情目录：{_builtInInfo.Directory}\n{_builtInInfo.HowToAddHint}";
            }
            catch { }

            var items = await _api.GetStickersAsync();
            _packs = await _api.GetStickerPacksAsync();
            _allStickers.Clear();
            _allStickers.AddRange(items);

            if (!IsValidTab(_activeTabKey)) _activeTabKey = "all";

            var userPackNames = _packs.UserPacks.Select(p => p.Name).ToArray();
            _packSelector.ItemsSource = userPackNames;

            var targetId = selectId ?? _selected?.Id;
            _selected = _allStickers.FirstOrDefault(x => x.Id == targetId) ?? _allStickers.FirstOrDefault();

            RenderPackTabs();
            UpdateImportButtonLabel();
            RenderGallery();
            if (_selected is not null) Select(_selected);
            else UpdateEditability();

            var builtInSummary = string.Join(" · ", _packs.BuiltInPacks.Select(p => $"{p.Name} {p.Count}"));
            var userCount = items.Count(x => x.Source == StickerSource.User);
            _status.Text = items.Count == 0
                ? "还没有表情：可点「+ 导入到内置」「+ 导入自定义表情」，或把图片放入内置目录后点「重新扫描」"
                : $"共 {items.Count} 个表情（{builtInSummary} · 自定义 {userCount}，{_packs.UserPacks.Count} 个自定义标签页）";
        }
        catch (Exception ex) { _status.Text = $"读取失败：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private bool IsValidTab(string key) =>
        key == "all" ||
        (key.StartsWith("builtin:", StringComparison.Ordinal) &&
         _packs.BuiltInPacks.Any(p => string.Equals(p.Name, key[8..], StringComparison.OrdinalIgnoreCase))) ||
        (key.StartsWith("user:", StringComparison.Ordinal) &&
         _packs.UserPacks.Any(p => string.Equals(p.Name, key[5..], StringComparison.OrdinalIgnoreCase)));

    private void RenderPackTabs()
    {
        _packTabsPanel.Children.Clear();

        void AddChip(Button chip)
        {
            chip.Margin = new Thickness(0, 0, 6, 4);
            _packTabsPanel.Children.Add(chip);
        }

        var allBtn = MakeChip($"全部 ({_allStickers.Count})", () => SetActiveTab("all"));
        allBtn.Classes.Set("primary", _activeTabKey == "all");
        AddChip(allBtn);

        foreach (var bp in _packs.BuiltInPacks)
        {
            var key = "builtin:" + bp.Name;
            var btn = MakeChip($"{bp.Name} ({bp.Count})", () => SetActiveTab(key));
            btn.Classes.Set("primary", string.Equals(_activeTabKey, key, StringComparison.OrdinalIgnoreCase));
            ToolTip.SetTip(btn, $"角色「{bp.Name}」专属内置表情包（仅同名角色在对话中会自动使用）");
            AddChip(btn);
        }

        foreach (var up in _packs.UserPacks)
        {
            var packName = up.Name;
            var key = "user:" + packName;
            var btn = MakeChip($"{packName} ({up.Count})", () => SetActiveTab(key));
            btn.Classes.Set("primary", string.Equals(_activeTabKey, key, StringComparison.OrdinalIgnoreCase));
            ToolTip.SetTip(btn, $"自定义标签页「{packName}」（右键可导入、重命名或删除）");
            btn.AddHandler(PointerPressedEvent, (_, args) =>
            {
                if (!args.GetCurrentPoint(btn).Properties.IsRightButtonPressed) return;
                args.Handled = true;
                var menuItems = new List<object>();

                var importItem = new MenuItem { Header = $"导入图片到「{packName}」" };
                importItem.Click += async (_, _) => await ImportAsync(asBuiltIn: false, targetPack: packName);
                menuItems.Add(importItem);

                var renameItem = new MenuItem { Header = "重命名标签页" };
                renameItem.Click += (_, _) => ShowInlinePrompt("重命名标签页", packName, "输入新的标签页名称…", async newName =>
                {
                    if (string.Equals(packName, newName, StringComparison.Ordinal)) return;
                    await _api.RenameStickerPackAsync(packName, newName);
                    Changed = true;
                    if (string.Equals(_activeTabKey, "user:" + packName, StringComparison.OrdinalIgnoreCase))
                        _activeTabKey = "user:" + newName;
                    await ReloadAsync(_selected?.Id);
                    _status.Text = $"已将标签页重命名为「{newName}」";
                });
                menuItems.Add(renameItem);

                if (_packs.UserPacks.Count > 1)
                {
                    var deleteItem = new MenuItem { Header = "删除标签页", Foreground = PryVisualTheme.Get("Error") };
                    deleteItem.Click += async (_, _) =>
                    {
                        try
                        {
                            await _api.DeleteStickerPackAsync(packName);
                            Changed = true;
                            if (string.Equals(_activeTabKey, "user:" + packName, StringComparison.OrdinalIgnoreCase))
                                _activeTabKey = "all";
                            await ReloadAsync(_selected?.Id);
                            _status.Text = $"已删除标签页「{packName}」（原有表情已移至保留标签页）";
                        }
                        catch (Exception ex) { _status.Text = $"删除失败：{PryErrorPresenter.Describe(ex).Headline}"; }
                    };
                    menuItems.Add(new Separator());
                    menuItems.Add(deleteItem);
                }

                var cm = new ContextMenu { ItemsSource = menuItems };
                btn.ContextMenu = cm;
                cm.Open(btn);
            }, RoutingStrategies.Tunnel, true);
            AddChip(btn);
        }

        var addPackBtn = MakeChip("+ 新建标签页", () => ShowInlinePrompt("新建标签页", "", "输入自定义标签页名称…", async newName =>
        {
            await _api.CreateStickerPackAsync(newName);
            Changed = true;
            _activeTabKey = "user:" + newName;
            await ReloadAsync(_selected?.Id);
            _status.Text = $"已新建自定义表情标签页「{newName}」";
        }));
        ToolTip.SetTip(addPackBtn, "新建自定义表情标签页并自由命名");
        AddChip(addPackBtn);
    }

    private void RenderGallery()
    {
        _galleryWrap.Children.Clear();
        _tileMap.Clear();

        var query = _searchBox.Text?.Trim() ?? "";
        var filtered = _allStickers.Where(s =>
        {
            var pack = ResolvePack(s);
            var tabMatch = _activeTabKey == "all" ||
                           (_activeTabKey.StartsWith("builtin:", StringComparison.Ordinal) &&
                            s.Source == StickerSource.BuiltIn &&
                            string.Equals(pack, _activeTabKey[8..], StringComparison.OrdinalIgnoreCase)) ||
                           (_activeTabKey.StartsWith("user:", StringComparison.Ordinal) &&
                            s.Source == StickerSource.User &&
                            string.Equals(pack, _activeTabKey[5..], StringComparison.OrdinalIgnoreCase));
            if (!tabMatch) return false;
            return query.Length == 0 ||
                   s.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                   pack.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                   s.Emotions.Any(e => e.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        }).ToArray();

        _galleryEmpty.Text = _activeTabKey.StartsWith("user:", StringComparison.Ordinal) && query.Length == 0
            ? $"自定义标签页「{_activeTabKey[5..]}」当前为空。\n点击上方「+ 导入到「{_activeTabKey[5..]}」」或右键标签页即可批量添加图片。"
            : _activeTabKey.StartsWith("builtin:", StringComparison.Ordinal) && query.Length == 0
                ? $"角色「{_activeTabKey[8..]}」的内置表情包当前为空。\n可点击「+ 导入到内置」，或在内置表情目录新建「{_activeTabKey[8..]}」子目录放入图片后点击「重新扫描」。"
                : "当前筛选下没有表情，可切换标签页或点击上方按钮批量导入。";
        _galleryEmpty.IsVisible = filtered.Length == 0;

        var (imgSize, tileW) = _density switch
        {
            StickerTileDensity.Small => (64.0, 86.0),
            StickerTileDensity.Large => (116.0, 140.0),
            _ => (88.0, 112.0)
        };
        var showLabel = _showLabelsBox.IsChecked == true;

        foreach (var sticker in filtered)
        {
            var image = new Image { Width = imgSize, Height = imgSize, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);

            var imageBox = new Grid { Width = imgSize, Height = imgSize };
            imageBox.Children.Add(image);
            if (sticker.IsAnimated)
            {
                imageBox.Children.Add(new Border
                {
                    Background = PryVisualTheme.Get("Accent"),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(4, 1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 1, 1, 0),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = "GIF",
                        FontSize = 9.5,
                        FontWeight = FontWeight.Bold,
                        Foreground = PryVisualTheme.Get("AccentText")
                    }
                });
            }

            var stack = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(imageBox);
            if (showLabel)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(sticker.Name) ? "未命名表情" : sticker.Name,
                    FontSize = _density == StickerTileDensity.Small ? 11 : 12,
                    Foreground = PryVisualTheme.Get("Text"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    MaxWidth = tileW - 14
                });
            }

            var isSelected = _selected?.Id == sticker.Id;
            var tile = new Border
            {
                Width = tileW,
                Padding = new Thickness(7),
                Margin = new Thickness(0, 0, 8, 8),
                CornerRadius = new CornerRadius(14),
                Background = PryVisualTheme.Get(isSelected ? "Selection" : "Card"),
                BorderBrush = PryVisualTheme.Get(isSelected ? "Accent" : "Border"),
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                Child = stack
            };
            tile.AttachedToVisualTree += (_, _) => tile.Cursor ??= new Cursor(StandardCursorType.Hand);
            var packLabel = ResolvePack(sticker);
            var tipTags = sticker.Emotions.Count == 0 ? "" : $" · {string.Join(" / ", sticker.Emotions.Take(4))}";
            var motionTip = string.IsNullOrWhiteSpace(sticker.MotionDescription) ? "" : $"\n画面动作：{sticker.MotionDescription}";
            ToolTip.SetTip(tile, $"{sticker.Name}{(sticker.IsAnimated ? " [GIF动图]" : "")}（{packLabel}）{tipTags}{motionTip}");

            var captured = sticker;
            tile.PointerPressed += (_, args) =>
            {
                var props = args.GetCurrentPoint(tile).Properties;
                if (props.IsLeftButtonPressed)
                {
                    Select(captured);
                    return;
                }
                if (!props.IsRightButtonPressed) return;
                args.Handled = true;
                Select(captured);
                if (!IsEditable(captured)) return;

                var menuItems = new List<object>();
                var renameItem = new MenuItem { Header = "重命名表情" };
                renameItem.Click += (_, _) => ShowInlinePrompt("重命名表情", captured.Name, "输入新的表情名称…", async newName =>
                {
                    await _api.UpdateStickerAsync(captured.Id,
                        new UpdateStickerRequest(newName, captured.Emotions, captured.InteractionRole, captured.LikelyBackchannel)
                        {
                            Pack = ResolvePack(captured),
                            MotionDescription = captured.MotionDescription
                        });
                    Changed = true;
                    await ReloadAsync(captured.Id);
                    _status.Text = $"已将表情重命名为「{newName}」";
                });
                menuItems.Add(renameItem);

                if (captured.Source == StickerSource.User && _packs.UserPacks.Count > 1)
                {
                    var currentPack = ResolvePack(captured);
                    var moveItems = _packs.UserPacks
                        .Where(p => !string.Equals(p.Name, currentPack, StringComparison.OrdinalIgnoreCase))
                        .Select(p =>
                        {
                            var dest = p.Name;
                            var mi = new MenuItem { Header = dest };
                            mi.Click += async (_, _) =>
                            {
                                try
                                {
                                    await _api.UpdateStickerAsync(captured.Id,
                                        new UpdateStickerRequest(captured.Name, captured.Emotions, captured.InteractionRole, captured.LikelyBackchannel)
                                        {
                                            Pack = dest,
                                            MotionDescription = captured.MotionDescription
                                        });
                                    Changed = true;
                                    await ReloadAsync(captured.Id);
                                    _status.Text = $"已将「{captured.Name}」移动到「{dest}」";
                                }
                                catch (Exception ex) { _status.Text = $"移动失败：{PryErrorPresenter.Describe(ex).Headline}"; }
                            };
                            return mi;
                        }).ToArray();
                    if (moveItems.Length > 0)
                        menuItems.Add(new MenuItem { Header = "移动到标签页", ItemsSource = moveItems });
                }

                var delItem = new MenuItem { Header = "删除表情", Foreground = PryVisualTheme.Get("Error") };
                delItem.Click += async (_, _) => await DeleteAsync();
                menuItems.Add(new Separator());
                menuItems.Add(delItem);

                var cm = new ContextMenu { ItemsSource = menuItems };
                tile.ContextMenu = cm;
                cm.Open(tile);
            };

            _tileMap[sticker.Id] = tile;
            _galleryWrap.Children.Add(tile);
            _ = LoadThumbnailAsync(image, sticker.ContentUrl);
        }
    }

    private void RefreshTileSelectionHighlight()
    {
        foreach (var (id, tile) in _tileMap)
        {
            var active = _selected?.Id == id;
            tile.Background = PryVisualTheme.Get(active ? "Selection" : "Card");
            tile.BorderBrush = PryVisualTheme.Get(active ? "Accent" : "Border");
            tile.BorderThickness = new Thickness(active ? 2 : 1);
        }
    }

    private async Task LoadThumbnailAsync(Image image, string contentUrl)
    {
        DecodedImageAsset? media = null;
        if (_bitmaps is not null) media = await _bitmaps.GetMediaAsync(contentUrl);
        else
        {
            try
            {
                var content = await _api.DownloadAsync(contentUrl);
                media = await Task.Run(() => DecodedImageAsset.Decode(content.Bytes));
            }
            catch { }
        }
        if (media is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            AnimatedImagePlayer.Bind(image, media);
            image.IsVisible = true;
        });
    }

    private void Select(StickerResponse? item)
    {
        _selected = item;
        RefreshTileSelectionHighlight();
        UpdateEditability();
        if (item is null) return;

        var pack = ResolvePack(item);
        _name.Text = item.Name;
        _motionDescription.Text = item.MotionDescription ?? "";
        _emotions.Text = string.Join(", ", item.Emotions);
        _role.SelectedItem = RoleOptions.FirstOrDefault(r => string.Equals(r.Value, item.InteractionRole, StringComparison.OrdinalIgnoreCase))
                             ?? RoleOptions[0];
        UpdateRoleExplanation();
        _backchannel.IsChecked = item.LikelyBackchannel;

        if (item.Source == StickerSource.User)
        {
            _packSelector.SelectedItem = _packs.UserPacks
                .Select(p => p.Name)
                .FirstOrDefault(p => string.Equals(p, pack, StringComparison.OrdinalIgnoreCase))
                ?? _packs.UserPacks.FirstOrDefault()?.Name;
        }

        _sourceBadge.IsVisible = true;
        _sourceBadgeText.Text = item.Source == StickerSource.BuiltIn
            ? (IsEditable(item) ? $"自定义内置 · {pack}" : $"内置角色 · {pack}")
            : $"自定义 · {pack}";
        _animatedBadge.IsVisible = item.IsAnimated;
        _animatedBadgeText.Text = "GIF 动图";

        AnimatedImagePlayer.Unbind(_previewImage);
        _previewImage.Source = null;
        _previewImage.IsVisible = false;
        _previewEmpty.IsVisible = true;
        _ = LoadPreviewAsync(item.ContentUrl, ++_previewLoadRevision);
    }

    private static bool IsEditable(StickerResponse? item) =>
        item is not null && (item.Source == StickerSource.User || item.Id.StartsWith(StickerCatalog.CustomBuiltInIdPrefix, StringComparison.Ordinal));

    private void UpdateEditability()
    {
        var canEdit = IsEditable(_selected);
        var isUser = _selected?.Source == StickerSource.User;
        var showMotion = _selected is not null && (_selected.IsAnimated || !string.IsNullOrWhiteSpace(_selected.MotionDescription) || canEdit);
        _name.IsEnabled = canEdit;
        _packFieldHost.IsVisible = isUser;
        _packSelector.IsEnabled = isUser;
        _motionFieldHost.IsVisible = showMotion;
        _motionDescription.IsEnabled = canEdit;
        _aiDescribeMotionBtn.IsVisible = canEdit && _selected?.IsAnimated == true;
        _emotions.IsEnabled = canEdit;
        _role.IsEnabled = canEdit;
        _backchannel.IsEnabled = canEdit;
        _saveBtn.IsEnabled = canEdit;
        _deleteBtn.IsEnabled = canEdit;
        _readOnlyHint.IsVisible = _selected is not null && !canEdit;
    }

    private async Task LoadPreviewAsync(string url, long loadRevision)
    {
        DecodedImageAsset? media = null;
        if (_bitmaps is not null) media = await _bitmaps.GetMediaAsync(url);
        else
        {
            try
            {
                var content = await _api.DownloadAsync(url);
                media = await Task.Run(() => DecodedImageAsset.Decode(content.Bytes));
            }
            catch { }
        }
        if (media is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (loadRevision != _previewLoadRevision) return;
            AnimatedImagePlayer.Bind(_previewImage, media);
            _previewImage.IsVisible = true;
            _previewEmpty.IsVisible = false;
            if (media.IsAnimated)
            {
                _animatedBadge.IsVisible = true;
                _animatedBadgeText.Text = $"GIF 动图 · {media.FrameCount} 帧";
            }
        });
    }

    private async Task DescribeSelectedMotionAsync()
    {
        if (!IsEditable(_selected) || _selected is null) return;
        _aiDescribeMotionBtn.IsEnabled = false;
        _status.Text = "正在提取 GIF 关键帧连环画并由视觉模型分析连续动作…";
        try
        {
            var downloaded = await _api.DownloadAsync(_selected.ContentUrl);
            var storyboard = await Task.Run(() => DecodedImageAsset.RenderGifStoryboardPng(downloaded.Bytes));
            if (storyboard is null || storyboard.Length == 0)
            {
                _status.Text = "无法提取该动图的关键帧，请手动填写动图画面描述。";
                return;
            }
            await using var ms = new MemoryStream(storyboard, writable: false);
            var uploaded = await _api.UploadAsync(ms, "gif-storyboard.png", "image/png");
            var described = await _api.DescribeStickerMotionAsync(uploaded.Id, _selected.Name);
            if (!string.IsNullOrWhiteSpace(described.MotionDescription))
                _motionDescription.Text = described.MotionDescription;
            if (described.Emotions.Count > 0)
                _emotions.Text = string.Join(", ", described.Emotions);
            if (string.IsNullOrWhiteSpace(_name.Text) && !string.IsNullOrWhiteSpace(described.SuggestedName))
                _name.Text = described.SuggestedName;
            _status.Text = "已根据多关键帧生成动图画面描述，请点击「保存更改」生效。";
        }
        catch (Exception ex) { _status.Text = $"AI 识别失败：{PryErrorPresenter.Describe(ex).Headline}"; }
        finally { _aiDescribeMotionBtn.IsEnabled = true; }
    }

    private async Task RescanAsync()
    {
        try
        {
            _status.Text = "正在重新扫描内置表情目录与本地表情…";
            await _api.ReloadStickersAsync();
            Changed = true;
            await ReloadAsync(_selected?.Id);
        }
        catch (Exception ex) { _status.Text = $"扫描失败：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private void OpenBuiltInDirectory()
    {
        var dir = _builtInInfo?.Directory;
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            _status.Text = $"已打开内置表情目录（可新建以角色名命名的子目录存放专属表情，完成后点「重新扫描」）：{dir}";
        }
        catch (Exception ex) { _status.Text = $"无法打开目录：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private async Task ImportAsync(bool asBuiltIn, string targetPack)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = asBuiltIn ? $"导入到内置表情「{targetPack}」（支持多选）" : $"导入表情图片到「{targetPack}」（支持多选）",
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.ImageAll]
        });
        if (files.Count == 0) return;

        try
        {
            var localPaths = files
                .Select(f => (File: f, Path: f.TryGetLocalPath()))
                .Where(x => !string.IsNullOrWhiteSpace(x.Path) && File.Exists(x.Path))
                .ToArray();
            var gifTotal = localPaths.Count(x => StickerCatalog.IsAnimatedPath(x.Path));
            var gifIndex = 0;
            var ownerWindow = TopLevel.GetTopLevel(this) as Window;

            string? lastImportedId = null;
            var importedCount = 0;
            foreach (var entry in localPaths)
            {
                var path = entry.Path!;
                var fileName = entry.File.Name;
                var baseName = Path.GetFileNameWithoutExtension(fileName)?.Trim();
                var name = string.IsNullOrWhiteSpace(baseName) ? "未命名表情" : baseName;
                IReadOnlyList<string> defaultTags = [name];
                string? motionDescription = null;

                if (StickerCatalog.IsAnimatedPath(path) && ownerWindow is not null)
                {
                    gifIndex++;
                    var gifBytes = await File.ReadAllBytesAsync(path);
                    var dialog = new GifStickerImportDialog(_api, gifBytes, fileName, targetPack, gifIndex, gifTotal);
                    var review = await dialog.ShowDialog<GifStickerImportResult?>(ownerWindow);
                    if (review is null) continue;
                    name = review.Name;
                    motionDescription = review.MotionDescription;
                    defaultTags = review.Emotions;
                }

                await using var stream = File.OpenRead(path);
                var media = await _api.UploadAsync(stream, fileName, Mime(path));
                var imported = asBuiltIn
                    ? await _api.ImportBuiltInStickerAsync(media.Id, name, defaultTags, pack: targetPack, motionDescription: motionDescription)
                    : await _api.ImportStickerAsync(media.Id, name, defaultTags, pack: targetPack, motionDescription: motionDescription);
                if (!imported.LikelyBackchannel)
                {
                    try
                    {
                        imported = await _api.UpdateStickerAsync(imported.Id,
                            new UpdateStickerRequest(imported.Name, imported.Emotions, "reaction", true)
                            {
                                Pack = targetPack,
                                MotionDescription = motionDescription
                            });
                    }
                    catch { }
                }
                lastImportedId = imported.Id;
                importedCount++;
            }

            if (importedCount > 0)
            {
                Changed = true;
                _activeTabKey = (asBuiltIn ? "builtin:" : "user:") + targetPack;
                await ReloadAsync(lastImportedId);
                _status.Text = asBuiltIn
                    ? $"已导入 {importedCount} 个内置表情到「{targetPack}」（动图已保存连续画面描述）"
                    : $"已导入 {importedCount} 个表情到「{targetPack}」";
            }
        }
        catch (Exception ex) { _status.Text = $"导入失败：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private async Task SaveAsync()
    {
        if (!IsEditable(_selected) || string.IsNullOrWhiteSpace(_name.Text))
        {
            _status.Text = "请选择一个可编辑的表情并填写名称";
            return;
        }
        try
        {
            var roleVal = (_role.SelectedItem as StickerRoleOption)?.Value ?? "reaction";
            var packVal = _selected!.Source == StickerSource.User
                ? (_packSelector.SelectedItem as string ?? ResolvePack(_selected))
                : ResolvePack(_selected);
            await _api.UpdateStickerAsync(_selected.Id,
                new UpdateStickerRequest(_name.Text.Trim(), Tags(_emotions.Text), roleVal, _backchannel.IsChecked == true)
                {
                    Pack = packVal,
                    MotionDescription = _motionDescription.Text?.Trim() ?? ""
                });
            Changed = true;
            await ReloadAsync(_selected.Id);
            _status.Text = "表情设置已保存";
        }
        catch (Exception ex) { _status.Text = $"保存失败：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private async Task DeleteAsync()
    {
        if (!IsEditable(_selected)) return;
        try
        {
            await _api.DeleteStickerAsync(_selected!.Id);
            _selected = null;
            Changed = true;
            await ReloadAsync();
            _status.Text = "表情已删除";
        }
        catch (Exception ex) { _status.Text = $"无法删除：{PryErrorPresenter.Describe(ex).Headline}"; }
    }

    private static IReadOnlyList<string> Tags(string? value) =>
        (value ?? "").Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "image/jpeg"
    };
}
