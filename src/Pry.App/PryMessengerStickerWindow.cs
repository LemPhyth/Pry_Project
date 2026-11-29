using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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

    private enum StickerFilter { All, BuiltIn, User }
    private enum StickerTileDensity { Small, Medium, Large }

    private readonly PryBackendClient _api;
    private readonly UiBitmapCache? _bitmaps;
    private readonly List<StickerResponse> _allStickers = [];
    private readonly Dictionary<string, Border> _tileMap = new(StringComparer.Ordinal);

    private readonly TextBox _searchBox = new() { Watermark = "搜索表情名称或情绪标签…", MinHeight = 32, FontSize = 13 };
    private readonly WrapPanel _galleryWrap = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _galleryEmpty = new()
    {
        Text = "当前筛选下没有表情，可点击右上角「+ 导入表情」批量添加。",
        Foreground = PryVisualTheme.Get("Muted"),
        FontSize = 13,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(24),
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false
    };
    private readonly Button _filterAllBtn;
    private readonly Button _filterBuiltInBtn;
    private readonly Button _filterUserBtn;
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
    private readonly TextBlock _readOnlyHint = new()
    {
        Text = "内置表情为只读展示；导入「我的表情」后可自由编辑名称、情绪标签与 AI 使用策略。",
        FontSize = 12,
        Foreground = PryVisualTheme.Get("Muted"),
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false
    };
    private readonly TextBox _name = new() { Watermark = "表情名称", MaxLength = 80 };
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

    private StickerFilter _filter = StickerFilter.All;
    private StickerTileDensity _density = StickerTileDensity.Medium;
    private StickerResponse? _selected;

    public PryMessengerStickerWindow(PryBackendClient api) : this(api, null) { }

    public PryMessengerStickerWindow(PryBackendClient api, UiBitmapCache? bitmaps)
    {
        _api = api;
        _bitmaps = bitmaps;
        Background = PryVisualTheme.Get("Canvas");
        RenderOptions.SetBitmapInterpolationMode(_previewImage, BitmapInterpolationMode.MediumQuality);

        var importBtn = MakeButton("+ 导入表情", ImportAsync, primary: true);
        importBtn.CornerRadius = new CornerRadius(15);
        _saveBtn = MakeButton("保存更改", SaveAsync, primary: true);
        _saveBtn.CornerRadius = new CornerRadius(15);
        _deleteBtn = MakeButton("删除", DeleteAsync);
        _deleteBtn.Classes.Add("danger");
        var closeBtn = MakeButton("完成", () => CloseRequested?.Invoke());

        // Left Thumbnail Gallery Toolbar
        _filterAllBtn = MakeChip("全部", () => SetFilter(StickerFilter.All));
        _filterBuiltInBtn = MakeChip("内置", () => SetFilter(StickerFilter.BuiltIn));
        _filterUserBtn = MakeChip("我的", () => SetFilter(StickerFilter.User));

        _sizeSmallBtn = MakeChip("小图", () => SetDensity(StickerTileDensity.Small));
        _sizeMediumBtn = MakeChip("中图", () => SetDensity(StickerTileDensity.Medium));
        _sizeLargeBtn = MakeChip("大图", () => SetDensity(StickerTileDensity.Large));
        _showLabelsBox.IsCheckedChanged += (_, _) => RenderGallery();
        _searchBox.TextChanged += (_, _) => RenderGallery();

        var headerTop = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    Children = { PryUi.Heading("表情库"), PryUi.Hint("支持批量导入图片，拖动中间分隔条可自由调整预览画幅占比") }
                },
                importBtn
            }
        };
        Grid.SetColumn(importBtn, 1);

        var filterBar = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in new Control[] { _filterAllBtn, _filterBuiltInBtn, _filterUserBtn })
        {
            c.Margin = new Thickness(0, 0, 6, 4);
            filterBar.Children.Add(c);
        }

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
            Children = { filterBar, viewBar }
        };
        Grid.SetColumn(viewBar, 1);

        var galleryScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Grid { Children = { _galleryWrap, _galleryEmpty } }
        };

        var leftGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"),
            RowSpacing = 10,
            Margin = new Thickness(20, 18, 16, 16)
        };
        leftGrid.Children.Add(headerTop);
        Grid.SetRow(_searchBox, 1); leftGrid.Children.Add(_searchBox);
        Grid.SetRow(controlsRow, 2); leftGrid.Children.Add(controlsRow);
        Grid.SetRow(galleryScroll, 3); leftGrid.Children.Add(galleryScroll);

        var leftPane = new Border
        {
            Background = PryVisualTheme.Get("Sidebar"),
            Child = leftGrid
        };

        // Draggable splitter so the user can freely widen the left gallery or right inspector!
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
                    Children = { PryUi.Heading("表情详情"), _sourceBadge, _readOnlyHint }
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

        // Generous default 64% / 36% split favoring the left thumbnail gallery, freely resizable!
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
        AttachedToVisualTree += async (_, _) => await ReloadAsync();
    }

    public bool Changed { get; private set; }
    public event Action? CloseRequested;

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

    private void SetFilter(StickerFilter filter)
    {
        _filter = filter;
        SyncToolbarStates();
        RenderGallery();
    }

    private void SetDensity(StickerTileDensity density)
    {
        _density = density;
        SyncToolbarStates();
        RenderGallery();
    }

    private void SyncToolbarStates()
    {
        _filterAllBtn.Classes.Set("primary", _filter == StickerFilter.All);
        _filterBuiltInBtn.Classes.Set("primary", _filter == StickerFilter.BuiltIn);
        _filterUserBtn.Classes.Set("primary", _filter == StickerFilter.User);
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
            var items = await _api.GetStickersAsync();
            _allStickers.Clear();
            _allStickers.AddRange(items);
            var targetId = selectId ?? _selected?.Id;
            _selected = _allStickers.FirstOrDefault(x => x.Id == targetId) ?? _allStickers.FirstOrDefault();
            RenderGallery();
            if (_selected is not null) Select(_selected);
            else UpdateEditability();
            _status.Text = items.Count == 0 ? "还没有表情，点击「+ 导入表情」添加" : $"共 {items.Count} 个表情";
        }
        catch (Exception ex) { _status.Text = $"读取失败：{ex.Message}"; }
    }

    private void RenderGallery()
    {
        _galleryWrap.Children.Clear();
        _tileMap.Clear();

        var query = _searchBox.Text?.Trim() ?? "";
        var filtered = _allStickers.Where(s =>
            (_filter == StickerFilter.All ||
             (_filter == StickerFilter.BuiltIn && s.Source == StickerSource.BuiltIn) ||
             (_filter == StickerFilter.User && s.Source == StickerSource.User)) &&
            (query.Length == 0 ||
             s.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             s.Emotions.Any(e => e.Contains(query, StringComparison.CurrentCultureIgnoreCase)))).ToArray();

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

            var stack = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(image);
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
            var tipTags = sticker.Emotions.Count == 0 ? "" : $" · {string.Join(" / ", sticker.Emotions.Take(4))}";
            ToolTip.SetTip(tile, $"{sticker.Name}（{(sticker.Source == StickerSource.BuiltIn ? "内置" : "我的")}）{tipTags}");

            var captured = sticker;
            tile.PointerPressed += (_, args) =>
            {
                if (!args.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) return;
                Select(captured);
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
        Bitmap? bmp = null;
        if (_bitmaps is not null) bmp = await _bitmaps.GetAsync(contentUrl);
        else { try { var content = await _api.DownloadAsync(contentUrl); await using var s = new MemoryStream(content.Bytes); bmp = new Bitmap(s); } catch { } }
        if (bmp is null) return;
        await Dispatcher.UIThread.InvokeAsync(() => { image.Source = bmp; image.IsVisible = true; });
    }

    private void Select(StickerResponse? item)
    {
        _selected = item;
        RefreshTileSelectionHighlight();
        UpdateEditability();
        if (item is null) return;

        _name.Text = item.Name;
        _emotions.Text = string.Join(", ", item.Emotions);
        _role.SelectedItem = RoleOptions.FirstOrDefault(r => string.Equals(r.Value, item.InteractionRole, StringComparison.OrdinalIgnoreCase))
                             ?? RoleOptions[0];
        UpdateRoleExplanation();
        _backchannel.IsChecked = item.LikelyBackchannel;

        _sourceBadge.IsVisible = true;
        _sourceBadgeText.Text = item.Source == StickerSource.BuiltIn ? "内置表情" : "我的表情";
        _previewImage.Source = null;
        _previewImage.IsVisible = false;
        _previewEmpty.IsVisible = true;
        _ = LoadPreviewAsync(item.ContentUrl);
    }

    private void UpdateEditability()
    {
        var canEdit = _selected is { Source: StickerSource.User };
        _name.IsEnabled = canEdit;
        _emotions.IsEnabled = canEdit;
        _role.IsEnabled = canEdit;
        _backchannel.IsEnabled = canEdit;
        _saveBtn.IsEnabled = canEdit;
        _deleteBtn.IsEnabled = canEdit;
        _readOnlyHint.IsVisible = _selected is { Source: StickerSource.BuiltIn };
    }

    private async Task LoadPreviewAsync(string url)
    {
        Bitmap? bmp = null;
        if (_bitmaps is not null) bmp = await _bitmaps.GetAsync(url);
        else { try { var content = await _api.DownloadAsync(url); await using var s = new MemoryStream(content.Bytes); bmp = new Bitmap(s); } catch { } }
        if (bmp is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _previewImage.Source = bmp;
            _previewImage.IsVisible = true;
            _previewEmpty.IsVisible = false;
        });
    }

    private async Task ImportAsync()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入表情图片（支持多选）",
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.ImageAll]
        });
        if (files.Count == 0) return;

        try
        {
            string? lastImportedId = null;
            var importedCount = 0;
            foreach (var file in files)
            {
                var path = file.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                await using var stream = File.OpenRead(path);
                var media = await _api.UploadAsync(stream, file.Name, Mime(path));
                var imported = await _api.ImportStickerAsync(media.Id, Path.GetFileNameWithoutExtension(file.Name), []);
                // Ensure newly imported user stickers default to allowing listening backchannel feedback!
                if (!imported.LikelyBackchannel)
                {
                    try
                    {
                        imported = await _api.UpdateStickerAsync(imported.Id,
                            new UpdateStickerRequest(imported.Name, imported.Emotions, "reaction", true));
                    }
                    catch { }
                }
                lastImportedId = imported.Id;
                importedCount++;
            }

            if (importedCount > 0)
            {
                Changed = true;
                await ReloadAsync(lastImportedId);
                _status.Text = $"已导入 {importedCount} 个表情（默认允许作为倾听反馈）";
            }
        }
        catch (Exception ex) { _status.Text = $"导入失败：{ex.Message}"; }
    }

    private async Task SaveAsync()
    {
        if (_selected is null || _selected.Source != StickerSource.User || string.IsNullOrWhiteSpace(_name.Text))
        {
            _status.Text = "请选择一个用户表情并填写名称";
            return;
        }
        try
        {
            var roleVal = (_role.SelectedItem as StickerRoleOption)?.Value ?? "reaction";
            await _api.UpdateStickerAsync(_selected.Id,
                new UpdateStickerRequest(_name.Text.Trim(), Tags(_emotions.Text), roleVal, _backchannel.IsChecked == true));
            Changed = true;
            await ReloadAsync(_selected.Id);
            _status.Text = "表情设置已保存";
        }
        catch (Exception ex) { _status.Text = $"保存失败：{ex.Message}"; }
    }

    private async Task DeleteAsync()
    {
        if (_selected is null || _selected.Source != StickerSource.User) return;
        try
        {
            await _api.DeleteStickerAsync(_selected.Id);
            _selected = null;
            Changed = true;
            await ReloadAsync();
            _status.Text = "表情已删除";
        }
        catch (Exception ex) { _status.Text = $"无法删除：{ex.Message}"; }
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
