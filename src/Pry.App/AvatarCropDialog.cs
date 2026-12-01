using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Pry.App.Services;

namespace Pry.App;

public sealed record AvatarCropResult(
    byte[] ImageBytes,
    string ContentType,
    string SuggestedFileName,
    Bitmap PreviewBitmap,
    bool WasCropped);

/// <summary>
/// Interactive circular avatar cropper dialog shared by both user profile avatar
/// and character card avatar workflows. Supports drag-to-pan, cursor-centered wheel zoom,
/// slider/keyboard fine-tuning, live multi-size circular previews, lossless PNG export,
/// and an opt-out button to keep the original image uncropped.
/// </summary>
public sealed class AvatarCropDialog : Window
{
    private const double ViewportSize = 300.0;

    private readonly byte[] _sourceBytes;
    private readonly string _originalFileName;
    private readonly string _originalContentType;
    private readonly AvatarPreviewData _preview;

    private readonly AvatarCropCanvas _canvas;
    private readonly AvatarCirclePreview _largePreview;
    private readonly AvatarCirclePreview _smallPreview;
    private readonly Slider _zoomSlider;
    private readonly TextBlock _zoomValueText;
    private readonly TextBlock _outputMetaText;
    private readonly TextBlock _statusText;

    private bool _syncingSlider;
    private AvatarCropResult? _result;

    private AvatarCropDialog(
        string title,
        byte[] sourceBytes,
        string originalFileName,
        string originalContentType,
        AvatarPreviewData preview)
    {
        _sourceBytes = sourceBytes;
        _originalFileName = originalFileName;
        _originalContentType = originalContentType;
        _preview = preview;

        Title = title;
        Width = 656;
        Height = 524;
        MinWidth = 620;
        MinHeight = 500;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = PryVisualTheme.Get("Canvas");

        _canvas = new AvatarCropCanvas(preview.Bitmap, preview.NaturalWidth, preview.NaturalHeight, ViewportSize);
        _largePreview = new AvatarCirclePreview(preview.Bitmap, preview.NaturalWidth, preview.NaturalHeight, ViewportSize, 96);
        _smallPreview = new AvatarCirclePreview(preview.Bitmap, preview.NaturalWidth, preview.NaturalHeight, ViewportSize, 44);

        _zoomSlider = new Slider
        {
            Minimum = AvatarCropTransform.MinZoom,
            Maximum = AvatarCropTransform.MaxZoom,
            Value = 1.0,
            TickFrequency = 0.05,
            VerticalAlignment = VerticalAlignment.Center
        };
        _zoomValueText = new TextBlock
        {
            Text = "100%",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = PryVisualTheme.Get("Text"),
            Width = 44,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        _outputMetaText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = PryVisualTheme.Get("Muted"),
            TextWrapping = TextWrapping.Wrap
        };
        _statusText = new TextBlock
        {
            FontSize = 12,
            Foreground = PryVisualTheme.Get("Error"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };

        _canvas.TransformChanged += SyncUiFromCanvas;
        _zoomSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty || _syncingSlider) return;
            _canvas.SetZoomAroundCenter(_zoomSlider.Value);
        };

        var header = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                PryUi.Heading(title),
                new TextBlock
                {
                    Text = "拖动画面调整取景，滚轮或下方滑块缩放；双击画布可快速复位，支持方向键微调。",
                    FontSize = 12.5,
                    Foreground = PryVisualTheme.Get("Muted"),
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        var canvasFrame = new Border
        {
            Width = ViewportSize + 2,
            Height = ViewportSize + 2,
            CornerRadius = new CornerRadius(16),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(1),
            Background = Brush.Parse("#141821"),
            ClipToBounds = true,
            Child = _canvas
        };

        var zoomOutBtn = new Button
        {
            Content = "−",
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(zoomOutBtn, "缩小");
        zoomOutBtn.Click += (_, _) => _canvas.SetZoomAroundCenter(_canvas.Zoom - 0.15);

        var zoomInBtn = new Button
        {
            Content = "+",
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(zoomInBtn, "放大");
        zoomInBtn.Click += (_, _) => _canvas.SetZoomAroundCenter(_canvas.Zoom + 0.15);

        var zoomGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
            Children = { zoomOutBtn, _zoomSlider, zoomInBtn, _zoomValueText }
        };
        Grid.SetColumn(_zoomSlider, 1);
        Grid.SetColumn(zoomInBtn, 2);
        Grid.SetColumn(_zoomValueText, 3);

        var leftPane = new StackPanel
        {
            Spacing = 12,
            Width = ViewportSize + 2,
            Children = { canvasFrame, zoomGrid }
        };

        var previewSamples = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 4),
            Children =
            {
                BuildPreviewBadge(_largePreview, "资料卡 / 96px"),
                BuildPreviewBadge(_smallPreview, "气泡 / 44px")
            }
        };

        var resetBtn = new Button { Content = "重置构图", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(10) };
        resetBtn.Click += (_, _) => _canvas.Reset();

        var useOriginalBtn = new Button { Content = "使用原图（不裁剪）", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(10) };
        ToolTip.SetTip(useOriginalBtn, "保留原始文件不裁剪直接上传");
        useOriginalBtn.Click += (_, _) => ConfirmOriginal();

        var rightCard = new Border
        {
            Background = PryVisualTheme.Get("Sidebar"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16),
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "圆形头像实时预览", FontSize = 14, FontWeight = FontWeight.SemiBold },
                    previewSamples,
                    PryUi.Divider(),
                    new TextBlock
                    {
                        Text = $"原图尺寸：{preview.NaturalWidth} × {preview.NaturalHeight}",
                        FontSize = 12,
                        Foreground = PryVisualTheme.Get("Muted")
                    },
                    _outputMetaText,
                    new StackPanel { Spacing = 8, Margin = new Thickness(0, 6, 0, 0), Children = { resetBtn, useOriginalBtn } }
                }
            }
        };

        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 20,
            Children = { leftPane, rightCard }
        };
        Grid.SetColumn(rightCard, 1);

        var cancelBtn = new Button { Content = "取消", CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 7) };
        cancelBtn.Click += (_, _) => Close();

        var confirmBtn = new Button
        {
            Content = "确认裁剪",
            Classes = { "primary" },
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(22, 7)
        };
        confirmBtn.Click += (_, _) => ConfirmCrop();

        var footerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelBtn, confirmBtn }
        };

        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children = { _statusText, footerButtons }
        };
        Grid.SetColumn(footerButtons, 1);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 16,
            Margin = new Thickness(22, 18, 22, 18),
            Children = { header, body, footer }
        };
        Grid.SetRow(body, 1);
        Grid.SetRow(footer, 2);

        Content = root;

        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                Close();
            }
            else if (args.Key == Key.Enter)
            {
                args.Handled = true;
                ConfirmCrop();
            }
        };

        Closed += (_, _) => _preview.Dispose();
        Opened += (_, _) => _canvas.Focus();

        SyncUiFromCanvas();
    }

    public static async Task<AvatarCropResult?> ShowAsync(
        Window owner,
        string title,
        byte[] sourceBytes,
        string originalFileName,
        string originalContentType)
    {
        var preview = AvatarCropEngine.LoadPreview(sourceBytes);
        if (preview is null) return null;

        var dialog = new AvatarCropDialog(title, sourceBytes, originalFileName, originalContentType, preview);
        await dialog.ShowDialog(owner);
        return dialog._result;
    }

    private static StackPanel BuildPreviewBadge(Control previewControl, string label)
    {
        var ring = new Border
        {
            CornerRadius = new CornerRadius(999),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            ClipToBounds = true,
            Child = previewControl
        };
        return new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Children =
            {
                ring,
                new TextBlock
                {
                    Text = label,
                    FontSize = 11.5,
                    Foreground = PryVisualTheme.Get("Muted"),
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            }
        };
    }

    private void SyncUiFromCanvas()
    {
        _syncingSlider = true;
        _zoomSlider.Value = _canvas.Zoom;
        _syncingSlider = false;

        _zoomValueText.Text = $"{Math.Round(_canvas.Zoom * 100)}%";
        _largePreview.UpdateTransform(_canvas.Zoom, _canvas.OffsetX, _canvas.OffsetY);
        _smallPreview.UpdateTransform(_canvas.Zoom, _canvas.OffsetX, _canvas.OffsetY);

        var (_, _, srcSize) = AvatarCropTransform.ComputeSourceCropRect(
            _preview.NaturalWidth, _preview.NaturalHeight, ViewportSize,
            _canvas.Zoom, _canvas.OffsetX, _canvas.OffsetY);
        var outPx = AvatarCropTransform.ComputeOutputSize(srcSize);
        _outputMetaText.Text = $"裁剪输出：{outPx} × {outPx} 无损 PNG（不压缩画质）";
    }

    private void ConfirmCrop()
    {
        try
        {
            var croppedBytes = AvatarCropEngine.CropToPng(
                _sourceBytes, ViewportSize, _canvas.Zoom, _canvas.OffsetX, _canvas.OffsetY);
            if (croppedBytes is null || croppedBytes.Length == 0)
            {
                _statusText.Text = "裁剪失败，请尝试换一张图片或点击「使用原图」。";
                return;
            }

            using var ms = new MemoryStream(croppedBytes);
            var previewBmp = new Bitmap(ms);
            var stem = Path.GetFileNameWithoutExtension(_originalFileName);
            if (string.IsNullOrWhiteSpace(stem)) stem = "avatar";
            _result = new AvatarCropResult(croppedBytes, "image/png", $"{stem}-cropped.png", previewBmp, WasCropped: true);
            Close();
        }
        catch (Exception ex)
        {
            _statusText.Text = $"裁剪失败：{ex.Message}";
        }
    }

    private void ConfirmOriginal()
    {
        try
        {
            using var ms = new MemoryStream(_sourceBytes);
            var previewBmp = new Bitmap(ms);
            _result = new AvatarCropResult(_sourceBytes, _originalContentType, _originalFileName, previewBmp, WasCropped: false);
            Close();
        }
        catch (Exception ex)
        {
            _statusText.Text = $"无法读取原图：{ex.Message}";
        }
    }

    /// <summary>
    /// Interactive square crop canvas with circular cutout mask, checkerboard backdrop,
    /// subtle rule-of-thirds guides during drag, drag-pan, cursor-centered wheel zoom, and keyboard nudging.
    /// </summary>
    private sealed class AvatarCropCanvas : Control
    {
        private static readonly IBrush CheckerLight = new SolidColorBrush(Color.FromRgb(42, 46, 56));
        private static readonly IBrush CheckerDark = new SolidColorBrush(Color.FromRgb(30, 33, 41));
        private static readonly IBrush MaskBrush = new SolidColorBrush(Color.FromArgb(166, 8, 10, 16));
        private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)), 1);
        private static readonly IPen SubtleRingPen = new Pen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), 1.5);

        private readonly Bitmap _bitmap;
        private readonly int _naturalWidth;
        private readonly int _naturalHeight;
        private readonly double _size;

        private bool _dragging;
        private Point _dragStart;
        private double _originOffsetX;
        private double _originOffsetY;

        public double Zoom { get; private set; } = 1.0;
        public double OffsetX { get; private set; }
        public double OffsetY { get; private set; }

        public event Action? TransformChanged;

        public AvatarCropCanvas(Bitmap bitmap, int naturalWidth, int naturalHeight, double size)
        {
            _bitmap = bitmap;
            _naturalWidth = naturalWidth;
            _naturalHeight = naturalHeight;
            _size = size;

            Width = size;
            Height = size;
            Focusable = true;
            ClipToBounds = true;
            Cursor = new Cursor(StandardCursorType.SizeAll);
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
            AutomationProperties.SetName(this, "头像裁剪画布");
            AutomationProperties.SetHelpText(this, "左键拖动取景，滚轮缩放，方向键微调，双击复位。");
        }

        public void SetZoomAroundCenter(double targetZoom)
            => ApplyZoom(targetZoom, 0, 0);

        public void Reset()
        {
            Zoom = 1.0;
            OffsetX = 0;
            OffsetY = 0;
            InvalidateVisual();
            TransformChanged?.Invoke();
        }

        private void ApplyZoom(double targetZoom, double anchorRelX, double anchorRelY)
        {
            var (z, ox, oy) = AvatarCropTransform.ZoomAroundPoint(
                _naturalWidth, _naturalHeight, _size, Zoom, targetZoom, OffsetX, OffsetY, anchorRelX, anchorRelY);
            Zoom = z;
            OffsetX = ox;
            OffsetY = oy;
            InvalidateVisual();
            TransformChanged?.Invoke();
        }

        private void Nudge(double dx, double dy)
        {
            var (cx, cy) = AvatarCropTransform.ClampOffset(_naturalWidth, _naturalHeight, _size, Zoom, OffsetX + dx, OffsetY + dy);
            OffsetX = cx;
            OffsetY = cy;
            InvalidateVisual();
            TransformChanged?.Invoke();
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            Focus();
            if (e.ClickCount >= 2)
            {
                Reset();
                e.Handled = true;
                return;
            }
            _dragging = true;
            _dragStart = e.GetPosition(this);
            _originOffsetX = OffsetX;
            _originOffsetY = OffsetY;
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (!_dragging) return;
            var pos = e.GetPosition(this);
            var (cx, cy) = AvatarCropTransform.ClampOffset(
                _naturalWidth, _naturalHeight, _size, Zoom,
                _originOffsetX + (pos.X - _dragStart.X),
                _originOffsetY + (pos.Y - _dragStart.Y));
            OffsetX = cx;
            OffsetY = cy;
            InvalidateVisual();
            TransformChanged?.Invoke();
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (!_dragging) return;
            _dragging = false;
            e.Pointer.Capture(null);
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (_dragging)
            {
                _dragging = false;
                InvalidateVisual();
            }
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            var pos = e.GetPosition(this);
            var relX = pos.X - _size / 2.0;
            var relY = pos.Y - _size / 2.0;
            var delta = e.Delta.Y * 0.14;
            ApplyZoom(Zoom + delta, relX, relY);
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 2.0 : 8.0;
            switch (e.Key)
            {
                case Key.Left: Nudge(-step, 0); e.Handled = true; return;
                case Key.Right: Nudge(step, 0); e.Handled = true; return;
                case Key.Up: Nudge(0, -step); e.Handled = true; return;
                case Key.Down: Nudge(0, step); e.Handled = true; return;
                case Key.Add:
                case Key.OemPlus: SetZoomAroundCenter(Zoom + 0.12); e.Handled = true; return;
                case Key.Subtract:
                case Key.OemMinus: SetZoomAroundCenter(Zoom - 0.12); e.Handled = true; return;
            }
            base.OnKeyDown(e);
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var bounds = new Rect(0, 0, _size, _size);

            // Subtle checkerboard so transparent PNG edges remain clearly legible
            const double tile = 15.0;
            context.FillRectangle(CheckerDark, bounds);
            for (var y = 0.0; y < _size; y += tile)
            {
                var row = (int)(y / tile);
                for (var x = (row % 2 == 0 ? 0.0 : tile); x < _size; x += tile * 2)
                    context.FillRectangle(CheckerLight, new Rect(x, y, tile, tile));
            }

            // Image positioned with the exact same transform as the crop export
            var (left, top, width, height) = AvatarCropTransform.ComputeDrawRect(
                _naturalWidth, _naturalHeight, _size, Zoom, OffsetX, OffsetY);
            var srcRect = new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height);
            var dstRect = new Rect(left, top, width, height);
            context.DrawImage(_bitmap, srcRect, dstRect);

            // Translucent dark cutout outside the circular crop aperture
            var circleGeometry = new EllipseGeometry(bounds);
            var veilGeometry = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(bounds), circleGeometry);
            context.DrawGeometry(MaskBrush, null, veilGeometry);

            // Rule-of-thirds framing lines while dragging
            if (_dragging)
            {
                using (context.PushGeometryClip(circleGeometry))
                {
                    var third = _size / 3.0;
                    var twoThirds = third * 2.0;
                    context.DrawLine(GridPen, new Point(third, 0), new Point(third, _size));
                    context.DrawLine(GridPen, new Point(twoThirds, 0), new Point(twoThirds, _size));
                    context.DrawLine(GridPen, new Point(0, third), new Point(_size, third));
                    context.DrawLine(GridPen, new Point(0, twoThirds), new Point(_size, twoThirds));
                }
            }

            // Crisp aperture ring
            var ringPen = _dragging
                ? new Pen(PryVisualTheme.Get("Accent"), 2.2)
                : SubtleRingPen;
            var center = new Point(_size / 2.0, _size / 2.0);
            var radius = _size / 2.0 - 1.0;
            context.DrawEllipse(null, ringPen, center, radius, radius);
        }
    }

    /// <summary>
    /// Live circular preview synced directly to AvatarCropTransform (zero allocations per frame).
    /// </summary>
    private sealed class AvatarCirclePreview : Control
    {
        private readonly Bitmap _bitmap;
        private readonly int _naturalWidth;
        private readonly int _naturalHeight;
        private readonly double _viewportSize;
        private readonly double _diameter;

        private double _zoom = 1.0;
        private double _offsetX;
        private double _offsetY;

        public AvatarCirclePreview(Bitmap bitmap, int naturalWidth, int naturalHeight, double viewportSize, double diameter)
        {
            _bitmap = bitmap;
            _naturalWidth = naturalWidth;
            _naturalHeight = naturalHeight;
            _viewportSize = viewportSize;
            _diameter = diameter;

            Width = diameter;
            Height = diameter;
            ClipToBounds = true;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        }

        public void UpdateTransform(double zoom, double offsetX, double offsetY)
        {
            _zoom = zoom;
            _offsetX = offsetX;
            _offsetY = offsetY;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var bounds = new Rect(0, 0, _diameter, _diameter);
            using var clip = context.PushGeometryClip(new EllipseGeometry(bounds));
            context.FillRectangle(PryVisualTheme.Get("Selection"), bounds);

            var (left, top, width, height) = AvatarCropTransform.ComputeDrawRect(
                _naturalWidth, _naturalHeight, _viewportSize, _zoom, _offsetX, _offsetY);
            var ratio = _diameter / _viewportSize;
            var srcRect = new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height);
            var dstRect = new Rect(left * ratio, top * ratio, width * ratio, height * ratio);
            context.DrawImage(_bitmap, srcRect, dstRect);
        }
    }
}
