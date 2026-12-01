using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Pry.App.Services;
using Pry.Client;

namespace Pry.App;

internal sealed record GifStickerImportResult(string Name, string MotionDescription, IReadOnlyList<string> Emotions);

/// <summary>
/// Dedicated animated-GIF sticker import review dialog:
/// plays the GIF live so the user sees the motion loop, guides them to describe the dynamic
/// sequence (instead of a static still image), and offers 1-click multi-keyframe storyboard AI analysis.
/// </summary>
internal sealed class GifStickerImportDialog : Window
{
    private readonly PryBackendClient _api;
    private readonly byte[] _gifBytes;
    private readonly string _fileName;
    private readonly DecodedImageAsset? _previewAsset;

    private readonly Image _previewImage = new() { Width = 132, Height = 132, Stretch = Stretch.Uniform };
    private readonly TextBox _nameBox;
    private readonly TextBox _motionBox;
    private readonly TextBox _emotionsBox;
    private readonly TextBlock _statusText = new() { FontSize = 12, Foreground = PryVisualTheme.Get("Muted"), TextWrapping = TextWrapping.Wrap };
    private readonly Button _aiDescribeBtn;
    private readonly Button _confirmBtn;

    private GifStickerImportResult? _result;

    public GifStickerImportDialog(
        PryBackendClient api,
        byte[] gifBytes,
        string fileName,
        string targetPack,
        int index,
        int total)
    {
        _api = api;
        _gifBytes = gifBytes;
        _fileName = fileName;
        _previewAsset = DecodedImageAsset.Decode(gifBytes, maxAnimatedEdgePx: 260);

        Title = total > 1 ? $"导入动图表情（{index}/{total}）" : "导入动图表情";
        Width = 560;
        Height = 520;
        MinWidth = 480;
        MinHeight = 460;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = PryVisualTheme.Get("Canvas");

        var baseName = Path.GetFileNameWithoutExtension(fileName)?.Trim();
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "动图表情";

        RenderOptions.SetBitmapInterpolationMode(_previewImage, BitmapInterpolationMode.MediumQuality);
        if (_previewAsset is not null)
            AnimatedImagePlayer.Bind(_previewImage, _previewAsset);

        var frameBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3),
            Background = PryVisualTheme.Get("BadgeSurface"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = _previewAsset is { IsAnimated: true }
                    ? $"GIF 动图 · {_previewAsset.FrameCount} 帧 · 导入至「{targetPack}」"
                    : $"GIF 动图 · 导入至「{targetPack}」",
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = PryVisualTheme.Get("BadgeText")
            }
        };

        var previewFrame = new Border
        {
            Width = 148,
            Height = 148,
            CornerRadius = new CornerRadius(16),
            Background = PryVisualTheme.Get("Sidebar"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(1),
            Child = _previewImage
        };

        var headerInfo = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                PryUi.Heading(total > 1 ? $"为动图描述画面动作（{index}/{total}）" : "为动图描述画面动作"),
                frameBadge,
                new TextBlock
                {
                    Text = "GIF 是连续动画，发送给 AI 时仅传文字描述、不发送像素。\n请描述动图的连续画面与动作变化（而非静态单帧），让角色真正理解这个动图。",
                    FontSize = 12,
                    LineHeight = 17.5,
                    Foreground = PryVisualTheme.Get("Muted"),
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        var topRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 16
        };
        topRow.Children.Add(previewFrame);
        Grid.SetColumn(headerInfo, 1);
        topRow.Children.Add(headerInfo);

        _nameBox = new TextBox { Text = baseName, MaxLength = 80, Watermark = "表情名称（如：探头冒泡、连连摇头）" };
        _motionBox = new TextBox
        {
            Watermark = "描述动图的连续动作过程，例如：小猫先歪头盯着看，接着快速左右摇头表示拒绝…",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 76,
            MaxHeight = 110,
            MaxLength = 300
        };
        _emotionsBox = new TextBox
        {
            Text = baseName,
            Watermark = "情绪与使用场景标签，逗号分隔（如：摇头, 拒绝, 傲娇, 可爱）"
        };

        _aiDescribeBtn = new Button
        {
            Content = "✦ AI 识别动图连续画面",
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 5),
            FontSize = 12
        };
        ToolTip.SetTip(_aiDescribeBtn, "自动抽取动图时间顺序关键帧连环画，由视觉模型识别连续动作并填写名称与标签");
        _aiDescribeBtn.Click += async (_, _) => await RunAiMotionDescribeAsync();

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
                _aiDescribeBtn
            }
        };
        Grid.SetColumn(_aiDescribeBtn, 1);

        var motionSection = new StackPanel { Spacing = 6, Children = { motionHeader, _motionBox } };

        _confirmBtn = new Button
        {
            Content = total > 1 && index < total ? "保存并继续下一个" : "确认导入动图",
            Classes = { "primary" },
            CornerRadius = new CornerRadius(14)
        };
        _confirmBtn.Click += (_, _) => Confirm();

        var skipBtn = new Button
        {
            Content = total > 1 ? "跳过此动图" : "取消",
            CornerRadius = new CornerRadius(14)
        };
        skipBtn.Click += (_, _) => { _result = null; Close(null); };

        var actions = PryUi.Actions(skipBtn, _confirmBtn);
        actions.HorizontalAlignment = HorizontalAlignment.Right;

        var form = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(20, 18, 20, 14),
            Children =
            {
                topRow,
                PryUi.Divider(),
                PryUi.Field("名称", _nameBox),
                motionSection,
                PryUi.Field("情绪与关键词标签（逗号分隔）", _emotionsBox),
                _statusText
            }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children =
            {
                new ScrollViewer { Content = form },
                PryUi.Footer(actions)
            }
        };
        Grid.SetRow(root.Children[1], 1);

        Content = root;
        Opened += (_, _) => Dispatcher.UIThread.Post(() => _motionBox.Focus(), DispatcherPriority.Input);
        Closed += (_, _) =>
        {
            AnimatedImagePlayer.Unbind(_previewImage);
            _previewAsset?.Dispose();
        };
    }

    private void Confirm()
    {
        var name = _nameBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
        {
            _statusText.Text = "请填写表情名称";
            _nameBox.Focus();
            return;
        }
        var motion = _motionBox.Text?.Trim() ?? "";
        var tags = (_emotionsBox.Text ?? "")
            .Split([',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (tags.Length == 0) tags = [name];

        _result = new GifStickerImportResult(name, motion, tags);
        Close(_result);
    }

    private async Task RunAiMotionDescribeAsync()
    {
        _aiDescribeBtn.IsEnabled = false;
        _confirmBtn.IsEnabled = false;
        _statusText.Text = "正在提取 GIF 时间顺序关键帧并由视觉模型分析连续动作…";
        try
        {
            var storyboard = await Task.Run(() => DecodedImageAsset.RenderGifStoryboardPng(_gifBytes));
            if (storyboard is null || storyboard.Length == 0)
            {
                _statusText.Text = "无法提取该动图的关键帧，请手动描述动图画面。";
                return;
            }
            await using var ms = new MemoryStream(storyboard, writable: false);
            var uploaded = await _api.UploadAsync(ms, "gif-storyboard.png", "image/png");
            var described = await _api.DescribeStickerMotionAsync(uploaded.Id, _fileName);

            if (!string.IsNullOrWhiteSpace(described.SuggestedName))
                _nameBox.Text = described.SuggestedName;
            if (!string.IsNullOrWhiteSpace(described.MotionDescription))
                _motionBox.Text = described.MotionDescription;
            if (described.Emotions.Count > 0)
                _emotionsBox.Text = string.Join(", ", described.Emotions);
            _statusText.Text = "已根据多帧关键画生成连续动作描述，你可以按需微调后导入。";
        }
        catch (Exception ex)
        {
            _statusText.Text = PryErrorPresenter.Describe(ex).Headline;
        }
        finally
        {
            _aiDescribeBtn.IsEnabled = true;
            _confirmBtn.IsEnabled = true;
        }
    }
}
