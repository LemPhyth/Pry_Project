using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;

namespace Pry.App.DesktopPet;

/// <summary>
/// Frameless transparent native desktop pet window for Pry:
/// - Idle: hollow bold-line cat ears + Image-1 broad cobalt school-ribbon bow + chunky yellow 4-pointed star.
/// - Interactive: bow rotates and retracts into the enlarged clamping 4-pointed star (~1.5x); a SINGLE thick
///   matte-black headband input bar slides out to the LEFT or RIGHT; recent chat bubbles float above on a 100%
///   transparent background with whole-bubble soft depth fade (zero harsh rectangular clipping).
/// - Integrated Star Send/Stop/Collapse: clicking the yellow star sends when text/attachments are present,
///   stops when generating, or smoothly collapses back to the bow when empty.
/// - Live needle-arm physics: the star's clamping point reacts distinctly to typing, deleting, and bulk pasting!
/// </summary>
public sealed class DesktopPetWindow : Window, IMessengerStreamSurface
{
    private static readonly SolidColorBrush OutlinePlum = new(Color.Parse("#3D224B"));
    private static readonly SolidColorBrush BarBlackFlat = new(Color.Parse("#FF1A1622"));
    private static readonly SolidColorBrush BarOuterInk = new(Color.Parse("#FF0D0A12"));
    private static readonly SolidColorBrush BarSurfaceHover = new(Color.Parse("#FF2B2438"));
    private static readonly SolidColorBrush StarYellowFlat = new(Color.Parse("#FFFCE14B"));
    private static readonly SolidColorBrush BowBlueFlat = new(Color.Parse("#FF4B84E8"));
    private static readonly SolidColorBrush BubblePryWhite = new(Color.Parse("#FFFFFDFB"));
    private static readonly SolidColorBrush BubbleInkText = new(Color.Parse("#FF261830"));
    private static readonly SolidColorBrush TextLight = new(Color.Parse("#FFF7F5FC"));
    private static readonly SolidColorBrush TextMuted = new(Color.Parse("#FFA9A1BA"));
    private static readonly SolidColorBrush ChipSurface = new(Color.Parse("#FFFFF7D1"));

    private static readonly LinearGradientBrush SoftTopFeatherMask = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#00FFFFFF"), 0.00),
            new GradientStop(Color.Parse("#99FFFFFF"), 0.11),
            new GradientStop(Color.Parse("#FFFFFFFF"), 0.24),
            new GradientStop(Color.Parse("#FFFFFFFF"), 1.00)
        }
    };

    private static readonly HashSet<string> SupportedDropExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".txt", ".md", ".csv", ".docx"
    };

    private readonly PryBackendClient _api;
    private readonly DesktopPetRegistry _registry;
    private readonly ConversationSyncBus? _syncBus;
    private readonly UiBitmapCache _bitmaps;
    private readonly DesktopPetMotionController _motion = new();
    private readonly DesktopPetMouseLease _mouseLease = new();
    private readonly DesktopPetSoundEngine _sound = new();
    private readonly MessengerTurnStatus _turnStatus = new();
    private IDesktopPetStageControl _bowControl;
    private string _activePetId = DesktopPetRegistry.DefaultPetId;
    private readonly Panel _viewportHost;
    private readonly Canvas _rootCanvas;
    private readonly TranslateTransform _viewportTranslate = new(0, 0);
    private readonly ScaleTransform _rootScale = new(1, 1);

    // Separate companion overlay HWND for chat bar / floating bubbles / sticker tray / mini toast.
    // Keeps this compact 152x196 pet HWND permanently fixed in size & position across expand/collapse
    // so Windows DWM NEVER produces a 1-frame top-left teleport or vertical jump!
    private readonly Window _overlayWindow;
    private readonly Panel _overlayViewportHost;
    private readonly Canvas _overlayCanvas;
    private readonly TranslateTransform _overlayTranslate = new(0, 0);
    private readonly ScaleTransform _overlayScale = new(1, 1);

    // 1. Thick Black Headband Input Bar (Send integrated into the yellow 4-pointed star!)
    private readonly Border _inputBarClipHost;
    private readonly Border _inputBarCard;
    private readonly Grid _barGrid;
    private readonly TranslateTransform _inputBarSlide = new(DesktopPetGeometry.InputBarRect.Width, 0);
    private readonly Button _stickerButton;
    private readonly Button _attachButton;
    private readonly TextBox _composerBox;

    // 2. Transparent Floating Recent Chat Bubbles
    private readonly Grid _floatingBubblesHost;
    private readonly StackPanel _floatingBubblesStack;
    private readonly Button _backToLatestPill;
    private readonly Border _thinkingBubble;
    private readonly Control _thinkingDots;
    private readonly TextBlock _thinkingLabel;
    private readonly Border _statusNoticePill;
    private readonly TextBlock _statusNoticeText;
    private readonly TranslateTransform _bubblesSlide = new(0, 14);

    // 3. Staged Drag-and-Drop Attachments Strip & Drop Highlight Pill
    private readonly WrapPanel _attachmentsPanel;
    private readonly Border _attachmentsHost;
    private readonly Border _dropCuePill;

    // 4. Floating Bold-Line Quick Sticker Picker Tray
    private readonly Border _stickerTrayHost;
    private readonly WrapPanel _stickerGrid;
    private readonly Button _stickerTabAll;
    private readonly Button _stickerTabBuiltIn;
    private readonly Button _stickerTabUser;
    private readonly TextBlock _stickerStatusText;

    // 5. Folded-mode mini reaction toast & hover orbital buttons
    private readonly Border _toastClipHost;
    private readonly Border _toastCard;
    private readonly TranslateTransform _toastSlide = new(DesktopPetGeometry.ToastRect.Width, 0);
    private readonly TextBlock _toastTitleText;
    private readonly TextBlock _toastBodyText;
    private readonly StackPanel _quickActionsBar;
    private readonly TranslateTransform _quickActionsSlide = new(0, -6);

    private readonly DispatcherTimer _frameTimer;
    private readonly DispatcherTimer _mouseLeaseTimer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastClockSeconds;

    private DesktopPetPreferences _preferences = new();
    private ClientPreferencesResponse? _clientPreferences;
    private MediaUploadPolicyResponse? _mediaPolicy;
    private CharacterSummaryResponse? _character;
    private readonly List<ChatMessage> _recentMessages = [];
    private readonly List<StagedPetAttachment> _attachments = [];
    private readonly List<StickerResponse> _stickers = [];
    private StickerFilterMode _stickerFilter = StickerFilterMode.All;

    private string? _conversationId;
    private long _roomRevision;
    private long _messageLoadRevision;
    private long _lastKnownAssistantMessageId;
    private long _acknowledgedReadId;
    private int _bubbleScrollOffset;
    private double _actualBubblesHeight;
    private int _lastComposerLength;
    private bool _suppressTypingMotion;
    private bool _pasteKeyPending;
    private bool _replyBusy;
    private bool _sendingTurn;
    private bool _stoppingTurn;
    private bool _interactionBusy;
    private bool _uploadingFiles;
    private bool _stickerTrayOpen;
    private bool _dragFileOver;
    private bool _disposed;
    private bool _hasPositioned;
    private bool _lastClickThroughState;
    private bool? _overlayLastClickThroughState;
    private bool _overlayOwnerAttached;
    private bool _menuOpen;
    private DesktopPetViewportMode _viewportMode = DesktopPetViewportMode.CompactIdle;
    private bool _viewportExpandRight;
    private double _viewportScale = 1.0;
    private PixelPoint? _preExpandCompactPosition;

    // Pointer / drag / double-tap tracking
    private bool _pointerDownOnPet;
    private bool _dragMoved;
    private DesktopPetHitZone _pointerDownZone;
    private PixelPoint _dragStartScreenPx;
    private PixelPoint _dragStartWindowPos;
    private PixelPoint _lastDragScreenPx;
    private double _lastDragSeconds;
    private bool _draggingBar;
    private PixelPoint _barDragStartScreen;
    private PixelPoint _barDragStartWindow;
    private CancellationTokenSource? _bowTapCts;
    private CancellationTokenSource? _eventCts;
    private CancellationTokenSource? _noticeCts;
    private ContextMenu? _petContextMenu;
    private Flyout? _interactionFlyout;

    public DesktopPetWindow(
        PryBackendClient api,
        DesktopPetRegistry? registry = null,
        ConversationSyncBus? syncBus = null)
    {
        _api = api;
        _registry = registry ?? new DesktopPetRegistry();
        _syncBus = syncBus;
        _bitmaps = new UiBitmapCache(api, 96);
        var initialProvider = _registry.Resolve(null);
        _activePetId = initialProvider.Descriptor.Id;
        _bowControl = initialProvider.CreateStageControl(_motion);

        var initialCompactRect = DesktopPetGeometry.GetViewportRect(DesktopPetViewportMode.CompactIdle, expandRight: false);
        Title = "Pry 桌宠";
        SystemDecorations = SystemDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        CanResize = false;
        Topmost = true;
        Width = initialCompactRect.Width;
        Height = initialCompactRect.Height;
        DragDrop.SetAllowDrop(this, true);
        ApplyLocalFlatStyles(this);

        // ---- 1. Thick Matte-Black Headband Input Bar (Send integrated directly onto the yellow 4-pointed star!) ----
        _stickerButton = CreateBarIconButton(PryIcons.Sticker, "发送快捷表情", async () => await ToggleStickerTrayAsync());
        _attachButton = CreateBarIconButton(PryIcons.Attach, "选择图片或文件（也支持直接拖进来）", async () => await PickAttachmentsAsync());

        _composerBox = new TextBox
        {
            Classes = { "pet-bar-input" },
            Watermark = "和普莱说两句…（点星星发送）",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 32,
            MaxHeight = 40,
            FontSize = 12.5,
            Padding = new Thickness(6, 4),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = TextLight,
            CaretBrush = StarYellowFlat,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        _composerBox.AddHandler(KeyDownEvent, Composer_KeyDown, RoutingStrategies.Tunnel);
        _composerBox.PropertyChanged += Composer_PropertyChanged;
        _composerBox.GotFocus += (_, _) => _mouseLease.HasKeyboardFocus = true;
        _composerBox.LostFocus += (_, _) => _mouseLease.HasKeyboardFocus = false;

        _barGrid = new Grid
        {
            ColumnSpacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };

        _inputBarCard = new Border
        {
            Width = DesktopPetGeometry.InputBarRect.Width,
            Height = DesktopPetGeometry.InputBarRect.Height,
            Background = BarBlackFlat,
            BorderBrush = BarOuterInk,
            BorderThickness = new Thickness(3.6),
            CornerRadius = new CornerRadius(24, 10, 10, 24),
            RenderTransform = _inputBarSlide,
            Opacity = 0,
            Child = _barGrid
        };
        _inputBarCard.PointerPressed += InputBar_PointerPressed;
        _inputBarCard.PointerMoved += InputBar_PointerMoved;
        _inputBarCard.PointerReleased += InputBar_PointerReleased;

        _inputBarClipHost = new Border
        {
            Width = DesktopPetGeometry.InputBarRect.Width,
            Height = DesktopPetGeometry.InputBarRect.Height,
            ClipToBounds = true,
            IsVisible = false,
            Child = _inputBarCard
        };

        // ---- 2. Transparent Floating Recent Chat Bubbles (ZERO Frame Box, ZERO Harsh Clip!) ----
        _floatingBubblesStack = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _thinkingLabel = new TextBlock
        {
            Text = "普莱思考中…", Foreground = BubbleInkText, FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _thinkingDots = UiMotion.CreateTypingDots();
        var stopInlineBtn = new Button
        {
            Content = "停止",
            Padding = new Thickness(7, 1),
            MinHeight = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Background = new SolidColorBrush(Color.Parse("#FFEF4D5A")),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };
        ToolTip.SetTip(stopInlineBtn, "停止这轮回复（继续打字可直接追加发送）");
        stopInlineBtn.Click += async (_, _) => await StopReplyAsync();
        _thinkingBubble = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = BubblePryWhite,
            BorderBrush = OutlinePlum,
            BorderThickness = new Thickness(3),
            CornerRadius = new CornerRadius(16, 16, 16, 5),
            Padding = new Thickness(11, 6),
            Margin = new Thickness(0, 4, 0, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 7,
                Children = { _thinkingDots, _thinkingLabel, stopInlineBtn }
            }
        };

        _statusNoticeText = new TextBlock
        {
            Text = "", Foreground = BubbleInkText, FontSize = 11.5, FontWeight = FontWeight.SemiBold
        };
        _statusNoticePill = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = ChipSurface,
            BorderBrush = OutlinePlum,
            BorderThickness = new Thickness(2.4),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4),
            Margin = new Thickness(0, 4, 0, 0),
            Child = _statusNoticeText
        };

        _backToLatestPill = new Button
        {
            Classes = { "pet-mini-pill" },
            IsVisible = false,
            Content = "↓ 回到最新消息",
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
            Padding = new Thickness(10, 4),
            MinHeight = 24,
            CornerRadius = new CornerRadius(12),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Background = BarBlackFlat,
            Foreground = StarYellowFlat,
            BorderBrush = OutlinePlum,
            BorderThickness = new Thickness(2.4),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        _backToLatestPill.Click += (_, _) =>
        {
            _bubbleScrollOffset = 0;
            RebuildFloatingBubbles();
        };

        var floatingColumn = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Spacing = 2,
            Children = { _floatingBubblesStack, _thinkingBubble, _statusNoticePill, _backToLatestPill }
        };

        _floatingBubblesHost = new Grid
        {
            Width = DesktopPetGeometry.FloatingBubblesMaxRect.Width,
            Height = DesktopPetGeometry.FloatingBubblesMaxRect.Height,
            Background = Brushes.Transparent,
            IsVisible = false,
            Opacity = 0,
            RenderTransform = _bubblesSlide,
            Children = { floatingColumn }
        };
        _floatingBubblesHost.PointerWheelChanged += FloatingBubbles_PointerWheelChanged;

        // ---- 3. Staged Drag-and-Drop Attachments Strip & Drop Highlight ----
        _attachmentsPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        _attachmentsHost = new Border
        {
            Width = DesktopPetGeometry.AttachmentStripRect.Width,
            MinHeight = 34,
            MaxHeight = 42,
            Background = Brushes.Transparent,
            IsVisible = false,
            Child = _attachmentsPanel
        };

        _dropCuePill = new Border
        {
            IsVisible = false,
            Width = 236,
            Height = 40,
            Background = StarYellowFlat,
            BorderBrush = OutlinePlum,
            BorderThickness = new Thickness(3.2),
            CornerRadius = new CornerRadius(20),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "✦ 松手即可发送给普莱",
                Foreground = BubbleInkText,
                FontSize = 13,
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        // ---- 4. Floating Bold-Line Quick Sticker Picker Tray ----
        _stickerTabAll = CreateStickerTab("全部", StickerFilterMode.All);
        _stickerTabBuiltIn = CreateStickerTab("普莱", StickerFilterMode.BuiltIn);
        _stickerTabUser = CreateStickerTab("自定义", StickerFilterMode.User);
        var closeTrayBtn = CreateBarIconButton(PryIcons.Close, "关闭表情面板", () => SetStickerTrayOpen(false));
        closeTrayBtn.Width = 24; closeTrayBtn.Height = 24; closeTrayBtn.MinHeight = 24;

        var trayHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto"),
            ColumnSpacing = 4,
            Margin = new Thickness(0, 0, 0, 8)
        };
        trayHeader.Children.Add(_stickerTabAll);
        Grid.SetColumn(_stickerTabBuiltIn, 1); trayHeader.Children.Add(_stickerTabBuiltIn);
        Grid.SetColumn(_stickerTabUser, 2); trayHeader.Children.Add(_stickerTabUser);
        Grid.SetColumn(closeTrayBtn, 4); trayHeader.Children.Add(closeTrayBtn);

        _stickerGrid = new WrapPanel { Orientation = Orientation.Horizontal };
        _stickerStatusText = new TextBlock
        {
            Text = "正在读取表情…", Foreground = TextMuted, FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        var stickerScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Grid { Children = { _stickerGrid, _stickerStatusText } }
        };
        var trayLayout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        trayLayout.Children.Add(trayHeader);
        Grid.SetRow(stickerScroll, 1); trayLayout.Children.Add(stickerScroll);

        _stickerTrayHost = new Border
        {
            Width = DesktopPetGeometry.StickerTrayRect.Width,
            Height = DesktopPetGeometry.StickerTrayRect.Height,
            Background = BarBlackFlat,
            BorderBrush = BarOuterInk,
            BorderThickness = new Thickness(3.4),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(12, 10),
            IsVisible = false,
            Child = trayLayout
        };

        // ---- 5. Folded-Mode Mini Reaction Toast ----
        _toastTitleText = new TextBlock
        {
            Text = "普莱", Foreground = OutlinePlum, FontSize = 11, FontWeight = FontWeight.Bold
        };
        _toastBodyText = new TextBlock
        {
            Text = "", Foreground = BubbleInkText, FontSize = 12, LineHeight = 17,
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
        };
        _toastCard = new Border
        {
            Width = DesktopPetGeometry.ToastRect.Width,
            MinHeight = 52,
            MaxHeight = DesktopPetGeometry.ToastRect.Height,
            Background = BubblePryWhite,
            BorderBrush = OutlinePlum,
            BorderThickness = new Thickness(3.2),
            CornerRadius = new CornerRadius(18, 18, 6, 18),
            Padding = new Thickness(12, 8, 14, 8),
            Cursor = new Cursor(StandardCursorType.Hand),
            RenderTransform = _toastSlide,
            Opacity = 0,
            Child = new StackPanel { Spacing = 2, Children = { _toastTitleText, _toastBodyText } }
        };
        _toastCard.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(_toastCard).Properties.IsLeftButtonPressed)
            {
                args.Handled = true;
                SetChatExpanded(true);
            }
            else if (args.GetCurrentPoint(_toastCard).Properties.IsRightButtonPressed)
            {
                args.Handled = true;
                _motion.DismissToast();
            }
        };
        _toastClipHost = new Border
        {
            Width = DesktopPetGeometry.ToastRect.Width,
            Height = DesktopPetGeometry.ToastRect.Height,
            ClipToBounds = true,
            IsVisible = false,
            Child = _toastCard
        };

        // ---- 6. Hover Orbital Quick Actions Bar ----
        var quickChatBtn = CreateOrbitalButton(PryIcons.ChatFilled, "展开对话输入框", () => SetChatExpanded(true));
        var quickPokeBtn = CreateOrbitalButton(PryIcons.Sparkle, "戳一戳普莱", async () => await TriggerPokeInteractionAsync());
        var quickMoreBtn = CreateOrbitalButton(PryIcons.MoreHorizontal, "更多互动动作", () => _ = OpenInteractionMenuAsync());
        _quickActionsBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = _quickActionsSlide,
            Children = { quickChatBtn, quickPokeBtn, quickMoreBtn }
        };

        // ---- 7. Split Stage: Fixed 152x196 Pet Window + Companion Slide-Out Overlay Window ----
        _rootCanvas = new Canvas
        {
            Width = DesktopPetGeometry.CanvasWidth,
            Height = DesktopPetGeometry.CanvasHeight,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative),
            RenderTransform = _viewportTranslate
        };

        _quickActionsBar.ZIndex = 14;
        _bowControl.VisualControl.ZIndex = 20;
        _bowControl.VisualControl.Cursor = new Cursor(StandardCursorType.Hand);
        _rootCanvas.Children.Add(_quickActionsBar);
        _rootCanvas.Children.Add(_bowControl.VisualControl);

        _viewportHost = new Panel
        {
            Width = initialCompactRect.Width,
            Height = initialCompactRect.Height,
            ClipToBounds = true,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative),
            RenderTransform = _rootScale,
            Children = { _rootCanvas }
        };
        Content = _viewportHost;

        _overlayCanvas = new Canvas
        {
            Width = DesktopPetGeometry.CanvasWidth,
            Height = DesktopPetGeometry.CanvasHeight,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative),
            RenderTransform = _overlayTranslate
        };

        _floatingBubblesHost.ZIndex = 8;
        _attachmentsHost.ZIndex = 11;
        _inputBarClipHost.ZIndex = 12;
        _toastClipHost.ZIndex = 13;
        _stickerTrayHost.ZIndex = 16;
        _dropCuePill.ZIndex = 18;

        _overlayCanvas.Children.Add(_floatingBubblesHost);
        _overlayCanvas.Children.Add(_attachmentsHost);
        _overlayCanvas.Children.Add(_inputBarClipHost);
        _overlayCanvas.Children.Add(_toastClipHost);
        _overlayCanvas.Children.Add(_stickerTrayHost);
        _overlayCanvas.Children.Add(_dropCuePill);

        _overlayViewportHost = new Panel
        {
            Width = DesktopPetGeometry.CanvasWidth,
            Height = DesktopPetGeometry.CanvasHeight,
            ClipToBounds = true,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative),
            RenderTransform = _overlayScale,
            Children = { _overlayCanvas }
        };

        _overlayWindow = new Window
        {
            Title = "Pry 桌宠交互层",
            SystemDecorations = SystemDecorations.None,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            CanResize = false,
            Topmost = true,
            Width = DesktopPetGeometry.CanvasWidth,
            Height = DesktopPetGeometry.CanvasHeight,
            Content = _overlayViewportHost
        };
        DragDrop.SetAllowDrop(_overlayWindow, true);
        ApplyLocalFlatStyles(_overlayWindow);
        _overlayWindow.AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        _overlayWindow.AddHandler(DragDrop.DragLeaveEvent, Window_DragLeave);
        _overlayWindow.AddHandler(DragDrop.DropEvent, Window_Drop);
        _overlayWindow.AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        _overlayWindow.Closing += (_, args) =>
        {
            if (_disposed) return;
            args.Cancel = true;
            HideOverlayWindow();
        };

        ApplyExpandDirectionLayout(expandRight: false, preserveScreenAnchor: false);
        ApplyCompactPetBounds(expandRight: false, petScale: 1.0, preserveScreenAnchor: false);
        UpdateStarTooltip();

        AttachStageControlHandlers(_bowControl.VisualControl);
        if (_syncBus is not null)
        {
            _syncBus.HistoryUpdated += OnBusHistoryUpdated;
            _syncBus.TurnStateChanged += OnBusTurnStateChanged;
        }

        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DragLeaveEvent, Window_DragLeave);
        AddHandler(DragDrop.DropEvent, Window_Drop);
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);

        _frameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _frameTimer.Tick += FrameTimer_Tick;

        _mouseLeaseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
        _mouseLeaseTimer.Tick += MouseLeaseTimer_Tick;

        Opened += (_, _) => OnWindowOpened();
        Closing += (_, args) =>
        {
            if (_disposed) return;
            args.Cancel = true;
            HidePet();
        };
    }

    public event Action? OpenMainWindowRequested;
    public event Action<DesktopPetPreferences>? PreferencesUpdatedByPet;
    public event Action? HiddenByUser;
    public event Action<bool>? ClickThroughLockChanged;
    public DesktopPetMode CurrentMode => _motion.Mode;
    public DesktopPetViewportMode CurrentViewportMode => _viewportMode;
    public bool IsClickThroughLocked => _mouseLease.ClickThroughLocked;
    private bool ExpandRight => _preferences.IsExpandRight;
    private bool HasDraftToSend => !string.IsNullOrWhiteSpace(_composerBox.Text) || _attachments.Count > 0;

    public void ApplyPreferences(DesktopPetPreferences preferences)
    {
        var previousScale = _viewportScale;
        var previousExpandRight = _viewportExpandRight;
        var previousTopmost = _preferences.AlwaysOnTop;
        _preferences = preferences;
        _sound.Enabled = preferences.IsSoundEnabled;

        if (previousTopmost != preferences.AlwaysOnTop)
        {
            var wasOverlayVisible = _overlayWindow.IsVisible;
            if (wasOverlayVisible) DetachOverlayOwner();
            Topmost = preferences.AlwaysOnTop;
            _overlayWindow.Topmost = preferences.AlwaysOnTop;
            if (wasOverlayVisible) EnsureOverlayZOrderAndOwner();
        }
        else
        {
            Topmost = preferences.AlwaysOnTop;
            _overlayWindow.Topmost = preferences.AlwaysOnTop;
        }

        var scale = Math.Clamp(preferences.Scale, 0.5, 3.0);

        if (previousExpandRight != preferences.IsExpandRight)
        {
            _preExpandCompactPosition = null;
            ApplyExpandDirectionLayout(preferences.IsExpandRight, preserveScreenAnchor: _hasPositioned);
        }
        else if (Math.Abs(scale - previousScale) > 0.001)
        {
            _preExpandCompactPosition = null;
            ApplyCompactPetBounds(preferences.IsExpandRight, scale, preserveScreenAnchor: _hasPositioned);
            RefreshVisibleOverlayBounds();
        }

        var desiredPetId = _registry.Resolve(preferences.PetId).Descriptor.Id;
        if (!string.Equals(desiredPetId, _activePetId, StringComparison.OrdinalIgnoreCase))
            SwapPetProvider(desiredPetId);
    }

    public void RefreshActivePetProvider()
    {
        var provider = _registry.Resolve(_preferences.PetId);
        SwapPetProvider(provider.Descriptor.Id, forceRecreate: true);
    }

    private void SwapPetProvider(string? petId, bool forceRecreate = false)
    {
        var provider = _registry.Resolve(petId);
        if (!forceRecreate && string.Equals(provider.Descriptor.Id, _activePetId, StringComparison.OrdinalIgnoreCase))
            return;

        var oldVisual = _bowControl.VisualControl;
        DetachStageControlHandlers(oldVisual);
        _rootCanvas.Children.Remove(oldVisual);

        _activePetId = provider.Descriptor.Id;
        _bowControl = provider.CreateStageControl(_motion);
        var nextVisual = _bowControl.VisualControl;
        nextVisual.ZIndex = 20;
        nextVisual.Cursor = new Cursor(StandardCursorType.Hand);
        Canvas.SetLeft(nextVisual, DesktopPetGeometry.GetBowStageLeft(ExpandRight));
        Canvas.SetTop(nextVisual, DesktopPetGeometry.BowStageTop);
        _rootCanvas.Children.Add(nextVisual);
        AttachStageControlHandlers(nextVisual);
        UpdateStarTooltip();
        _bowControl.InvalidateVisual();
    }

    private void AttachStageControlHandlers(Control visual)
    {
        visual.PointerPressed += Bow_PointerPressed;
        visual.PointerMoved += Bow_PointerMoved;
        visual.PointerReleased += Bow_PointerReleased;
    }

    private void DetachStageControlHandlers(Control visual)
    {
        visual.PointerPressed -= Bow_PointerPressed;
        visual.PointerMoved -= Bow_PointerMoved;
        visual.PointerReleased -= Bow_PointerReleased;
    }

    private void ApplyExpandDirectionLayout(bool expandRight, bool preserveScreenAnchor)
    {
        _motion.ExpandRight = expandRight;

        var bubblesRect = DesktopPetGeometry.GetFloatingBubblesMaxRect(expandRight);
        var attachRect = DesktopPetGeometry.GetAttachmentStripRect(expandRight);
        var barRect = DesktopPetGeometry.GetInputBarRect(expandRight);
        var toastRect = DesktopPetGeometry.GetToastRect(expandRight);
        var quickRect = DesktopPetGeometry.GetQuickActionsRect(expandRight);
        var stickerRect = DesktopPetGeometry.GetStickerTrayRect(expandRight);
        var bowLeft = DesktopPetGeometry.GetBowStageLeft(expandRight);

        Canvas.SetLeft(_floatingBubblesHost, bubblesRect.X);
        Canvas.SetTop(_floatingBubblesHost, bubblesRect.Y);
        Canvas.SetLeft(_attachmentsHost, attachRect.X);
        Canvas.SetTop(_attachmentsHost, attachRect.Y);
        Canvas.SetLeft(_inputBarClipHost, barRect.X);
        Canvas.SetTop(_inputBarClipHost, barRect.Y);
        Canvas.SetLeft(_toastClipHost, toastRect.X);
        Canvas.SetTop(_toastClipHost, toastRect.Y);
        Canvas.SetLeft(_quickActionsBar, quickRect.X + 4);
        Canvas.SetTop(_quickActionsBar, quickRect.Y + 2);
        Canvas.SetLeft(_stickerTrayHost, stickerRect.X);
        Canvas.SetTop(_stickerTrayHost, stickerRect.Y);
        Canvas.SetLeft(_dropCuePill, barRect.X + (barRect.Width - _dropCuePill.Width) / 2.0);
        Canvas.SetTop(_dropCuePill, barRect.Y - 50);
        Canvas.SetLeft(_bowControl.VisualControl, bowLeft);
        Canvas.SetTop(_bowControl.VisualControl, DesktopPetGeometry.BowStageTop);

        // Mirror thick black input bar caps and icon placement so the star-clamped end always has clean padding!
        _inputBarCard.CornerRadius = expandRight
            ? new CornerRadius(10, 24, 24, 10)
            : new CornerRadius(24, 10, 10, 24);
        _toastCard.CornerRadius = expandRight
            ? new CornerRadius(18, 18, 18, 6)
            : new CornerRadius(18, 18, 6, 18);

        _barGrid.Children.Clear();
        if (expandRight)
        {
            _barGrid.ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto");
            _barGrid.Margin = new Thickness(52, 0, 10, 0);
            Grid.SetColumn(_composerBox, 0); _barGrid.Children.Add(_composerBox);
            Grid.SetColumn(_attachButton, 1); _barGrid.Children.Add(_attachButton);
            Grid.SetColumn(_stickerButton, 2); _barGrid.Children.Add(_stickerButton);
        }
        else
        {
            _barGrid.ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*");
            _barGrid.Margin = new Thickness(10, 0, 52, 0);
            Grid.SetColumn(_stickerButton, 0); _barGrid.Children.Add(_stickerButton);
            Grid.SetColumn(_attachButton, 1); _barGrid.Children.Add(_attachButton);
            Grid.SetColumn(_composerBox, 2); _barGrid.Children.Add(_composerBox);
        }

        ApplyCompactPetBounds(
            expandRight,
            Math.Clamp(_preferences.Scale, 0.5, 3.0),
            preserveScreenAnchor: preserveScreenAnchor);
        RefreshVisibleOverlayBounds();

        _bowControl.InvalidateVisual();
    }

    private void ApplyCompactPetBounds(bool expandRight, double petScale, bool preserveScreenAnchor)
    {
        var oldExpandRight = _viewportExpandRight;
        var oldScale = _viewportScale;
        var clampedScale = Math.Clamp(petScale, 0.5, 3.0);
        var compactRect = DesktopPetGeometry.GetViewportRect(DesktopPetViewportMode.CompactIdle, expandRight);

        _viewportExpandRight = expandRight;
        _viewportScale = clampedScale;
        _viewportTranslate.X = -compactRect.X;
        _viewportTranslate.Y = -compactRect.Y;
        _viewportHost.Width = compactRect.Width;
        _viewportHost.Height = compactRect.Height;
        _rootScale.ScaleX = clampedScale;
        _rootScale.ScaleY = clampedScale;

        var widthDip = Math.Round(compactRect.Width * clampedScale);
        var heightDip = Math.Round(compactRect.Height * clampedScale);

        PixelPoint? nextPos = null;
        if (preserveScreenAnchor && _hasPositioned && Math.Abs(clampedScale - oldScale) > 0.001)
        {
            var anchored = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
                Position,
                DesktopPetViewportMode.CompactIdle,
                oldExpandRight,
                oldScale,
                DesktopPetViewportMode.CompactIdle,
                expandRight,
                clampedScale,
                RenderScaling);
            nextPos = ClampPositionToWorkArea(anchored, DesktopPetViewportMode.CompactIdle, expandRight, clampedScale);
        }

        var sizeChanged = Math.Abs(Width - widthDip) > 0.5 || Math.Abs(Height - heightDip) > 0.5;
        if (sizeChanged || nextPos is not null)
        {
            var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var targetPos = nextPos ?? Position;
            if (IsVisible && hwnd != IntPtr.Zero)
            {
                var widthPx = Math.Max(1, (int)Math.Round(widthDip * RenderScaling));
                var heightPx = Math.Max(1, (int)Math.Round(heightDip * RenderScaling));
                DesktopPetWin32.SetWindowBoundsNoActivate(hwnd, targetPos.X, targetPos.Y, widthPx, heightPx);
            }
            if (sizeChanged)
            {
                Width = widthDip;
                Height = heightDip;
            }
            if (nextPos is { } finalPos)
                Position = finalPos;
        }
    }

    private void SyncViewportMode(bool allowShrink = true)
    {
        var desired = DesktopPetGeometry.ResolveViewportMode(
            _motion.Mode,
            _motion.ChatSlideProgress,
            _motion.IsToastVisible,
            _dragFileOver);
        if (desired == _viewportMode) return;

        var isShrinking = desired < _viewportMode;
        if (isShrinking && (!allowShrink || _pointerDownOnPet || _motion.IsDragging || _draggingBar))
            return;

        if (desired == DesktopPetViewportMode.CompactIdle)
        {
            HideOverlayWindow();
            _viewportMode = DesktopPetViewportMode.CompactIdle;
            if (_preExpandCompactPosition is { } savedCompact)
            {
                _preExpandCompactPosition = null;
                var restored = ClampPositionToWorkArea(savedCompact, DesktopPetViewportMode.CompactIdle, _viewportExpandRight, _viewportScale);
                if (restored != Position)
                    Position = restored;
            }
            return;
        }

        var alignedOverlayPos = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
            Position,
            DesktopPetViewportMode.CompactIdle,
            _viewportExpandRight,
            _viewportScale,
            desired,
            _viewportExpandRight,
            _viewportScale,
            RenderScaling);
        var clampedOverlayPos = ClampPositionToWorkArea(alignedOverlayPos, desired, _viewportExpandRight, _viewportScale);

        if (clampedOverlayPos != alignedOverlayPos)
        {
            _preExpandCompactPosition ??= Position;
            var shiftedPetPos = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
                clampedOverlayPos,
                desired,
                _viewportExpandRight,
                _viewportScale,
                DesktopPetViewportMode.CompactIdle,
                _viewportExpandRight,
                _viewportScale,
                RenderScaling);
            if (shiftedPetPos != Position)
                Position = shiftedPetPos;
        }

        _viewportMode = desired;
        ShowOrUpdateOverlayWindow(desired, clampedOverlayPos);
    }

    private void RefreshVisibleOverlayBounds()
    {
        if (!_overlayWindow.IsVisible || _viewportMode == DesktopPetViewportMode.CompactIdle) return;
        var alignedOverlayPos = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
            Position,
            DesktopPetViewportMode.CompactIdle,
            _viewportExpandRight,
            _viewportScale,
            _viewportMode,
            _viewportExpandRight,
            _viewportScale,
            RenderScaling);
        var clampedOverlayPos = ClampPositionToWorkArea(alignedOverlayPos, _viewportMode, _viewportExpandRight, _viewportScale);
        if (clampedOverlayPos != alignedOverlayPos)
        {
            var shiftedPetPos = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
                clampedOverlayPos,
                _viewportMode,
                _viewportExpandRight,
                _viewportScale,
                DesktopPetViewportMode.CompactIdle,
                _viewportExpandRight,
                _viewportScale,
                RenderScaling);
            if (shiftedPetPos != Position)
                Position = shiftedPetPos;
        }
        ShowOrUpdateOverlayWindow(_viewportMode, clampedOverlayPos);
    }

    private void ShowOrUpdateOverlayWindow(DesktopPetViewportMode overlayMode, PixelPoint overlayPos)
    {
        if (_disposed || !IsVisible) return;
        var overlayRect = DesktopPetGeometry.GetViewportRect(overlayMode, _viewportExpandRight);
        _overlayTranslate.X = -overlayRect.X;
        _overlayTranslate.Y = -overlayRect.Y;
        _overlayViewportHost.Width = overlayRect.Width;
        _overlayViewportHost.Height = overlayRect.Height;
        _overlayScale.ScaleX = _viewportScale;
        _overlayScale.ScaleY = _viewportScale;

        var widthDip = Math.Round(overlayRect.Width * _viewportScale);
        var heightDip = Math.Round(overlayRect.Height * _viewportScale);
        _overlayWindow.Topmost = _preferences.AlwaysOnTop;
        _overlayWindow.Width = widthDip;
        _overlayWindow.Height = heightDip;
        _overlayWindow.Position = overlayPos;

        if (!_overlayWindow.IsVisible)
        {
            _overlayWindow.Show();
            _overlayLastClickThroughState = null;
        }

        var overlayHwnd = _overlayWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (overlayHwnd != IntPtr.Zero)
        {
            DesktopPetWin32.ApplyToolWindowStyle(overlayHwnd);
            var widthPx = Math.Max(1, (int)Math.Round(widthDip * RenderScaling));
            var heightPx = Math.Max(1, (int)Math.Round(heightDip * RenderScaling));
            DesktopPetWin32.SetWindowBoundsNoActivate(overlayHwnd, overlayPos.X, overlayPos.Y, widthPx, heightPx);
            EnsureOverlayZOrderAndOwner();
        }
    }

    private void EnsureOverlayZOrderAndOwner()
    {
        if (!_overlayWindow.IsVisible) return;
        var petHwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        var overlayHwnd = _overlayWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (petHwnd == IntPtr.Zero || overlayHwnd == IntPtr.Zero) return;
        DesktopPetWin32.SetOwnerWindow(petHwnd, overlayHwnd);
        DesktopPetWin32.PlaceWindowBehind(overlayHwnd, petHwnd);
        _overlayOwnerAttached = true;
    }

    private void DetachOverlayOwner()
    {
        if (!_overlayOwnerAttached) return;
        var petHwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (petHwnd != IntPtr.Zero)
            DesktopPetWin32.SetOwnerWindow(petHwnd, IntPtr.Zero);
        _overlayOwnerAttached = false;
    }

    private void HideOverlayWindow()
    {
        DetachOverlayOwner();
        _overlayLastClickThroughState = null;
        if (_overlayWindow.IsVisible)
            _overlayWindow.Hide();
    }

    private void MovePetAndOverlay(PixelPoint candidatePetPos)
    {
        if (_overlayWindow.IsVisible && _viewportMode != DesktopPetViewportMode.CompactIdle)
        {
            var candidateOverlayPos = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
                candidatePetPos,
                DesktopPetViewportMode.CompactIdle,
                _viewportExpandRight,
                _viewportScale,
                _viewportMode,
                _viewportExpandRight,
                _viewportScale,
                RenderScaling);
            var clampedOverlayPos = ClampPositionToWorkArea(candidateOverlayPos, _viewportMode, _viewportExpandRight, _viewportScale);
            var clampedPetPos = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
                clampedOverlayPos,
                _viewportMode,
                _viewportExpandRight,
                _viewportScale,
                DesktopPetViewportMode.CompactIdle,
                _viewportExpandRight,
                _viewportScale,
                RenderScaling);

            var petHwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var overlayHwnd = _overlayWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (petHwnd != IntPtr.Zero && overlayHwnd != IntPtr.Zero)
                DesktopPetWin32.MoveTwoWindowsNoActivate(petHwnd, clampedPetPos.X, clampedPetPos.Y, overlayHwnd, clampedOverlayPos.X, clampedOverlayPos.Y);

            Position = clampedPetPos;
            _overlayWindow.Position = clampedOverlayPos;
        }
        else
        {
            Position = ClampPositionToWorkArea(candidatePetPos, DesktopPetViewportMode.CompactIdle, _viewportExpandRight, _viewportScale);
        }
    }

    public void ShowPet()
    {
        if (_disposed) return;
        _mouseLease.IsWindowVisible = true;
        if (!IsVisible) Show();
        EnsureInitialPosition();
        _lastClockSeconds = _clock.Elapsed.TotalSeconds;
        _frameTimer.Start();
        _mouseLeaseTimer.Start();
        _ = SyncInitialContextAsync();
    }

    public void HidePet()
    {
        _mouseLease.IsWindowVisible = false;
        _mouseLease.Revoke();
        SetStickerTrayOpen(false);
        HideOverlayWindow();
        _viewportMode = DesktopPetViewportMode.CompactIdle;
        ApplyOsClickThrough(true);
        _frameTimer.Stop();
        _mouseLeaseTimer.Stop();
        CancelEventStream();
        if (IsVisible) Hide();
    }

    public void DisposePet()
    {
        if (_disposed) return;
        _disposed = true;
        if (_syncBus is not null)
        {
            _syncBus.HistoryUpdated -= OnBusHistoryUpdated;
            _syncBus.TurnStateChanged -= OnBusTurnStateChanged;
        }
        UiMotion.SetTypingDotsActive(_thinkingDots, false);
        _mouseLease.IsWindowVisible = false;
        _mouseLease.Revoke();
        _frameTimer.Stop();
        _mouseLeaseTimer.Stop();
        CancelBowTapDelay();
        CancelEventStream();
        _noticeCts?.Cancel();
        _noticeCts?.Dispose();
        _bitmaps.Clear();
        _sound.Dispose();
        DetachOverlayOwner();
        try { _overlayWindow.Close(); } catch { }
        try { Close(); } catch { }
    }

    public void SetActiveConversation(string? conversationId, CharacterSummaryResponse? character)
    {
        if (_disposed) return;
        if (character is not null) _character = character;
        if (string.IsNullOrWhiteSpace(conversationId) || conversationId == _conversationId) return;
        _ = AttachRoomAsync(conversationId);
    }

    public void SetChatExpanded(bool expanded)
    {
        var target = expanded ? DesktopPetMode.ChatOpen : DesktopPetMode.BowIdle;
        if (_motion.Mode == target)
        {
            if (expanded)
            {
                SyncViewportMode(allowShrink: false);
                FocusComposer();
            }
            return;
        }

        if (!expanded)
            SetStickerTrayOpen(false);
        else
            _toastClipHost.IsVisible = false;

        _motion.SetMode(target);
        _sound.Play(expanded ? DesktopPetSoundEffect.ExpandChat : DesktopPetSoundEffect.CollapseChat);
        if (expanded)
            SyncViewportMode(allowShrink: false);
        UpdateStarTooltip();
        UpdateFrameTimerPace();

        if (expanded)
        {
            _bubbleScrollOffset = 0;
            _ = SyncAndMarkReadAsync();
            Dispatcher.UIThread.Post(FocusComposer, DispatcherPriority.Input);
        }
        else
        {
            _mouseLease.HasKeyboardFocus = false;
        }
    }

    public void SetClickThroughLocked(bool locked)
    {
        _mouseLease.ClickThroughLocked = locked;
        if (locked)
        {
            ApplyOsClickThrough(true);
            ApplyOverlayOsClickThrough(true);
        }
        ClickThroughLockChanged?.Invoke(locked);
    }

    public void ReArmEventStream()
    {
        if (_disposed || !IsVisible || _conversationId is not { Length: > 0 } room) return;
        StartEventStream(room, _roomRevision);
    }

    private void OnWindowOpened()
    {
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        DesktopPetWin32.ApplyToolWindowStyle(hwnd);
        _lastClickThroughState = false;
        EnsureInitialPosition();
        _mouseLease.IsWindowVisible = true;
        _lastClockSeconds = _clock.Elapsed.TotalSeconds;
        _frameTimer.Start();
        _mouseLeaseTimer.Start();
        _ = SyncInitialContextAsync();
    }

    private void EnsureInitialPosition()
    {
        if (_hasPositioned) return;
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;
        Position = DesktopPetGeometry.DefaultRestingPosition(
            screen.WorkingArea, RenderScaling, Math.Clamp(_preferences.Scale, 0.5, 3.0), ExpandRight, DesktopPetViewportMode.CompactIdle);
        _hasPositioned = true;
    }

    private PixelPoint ClampPositionToWorkArea(
        PixelPoint candidate,
        DesktopPetViewportMode viewportMode,
        bool expandRight,
        double petScale)
    {
        var screen = Screens.ScreenFromPoint(candidate) ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return candidate;
        return DesktopPetGeometry.ClampWindowPosition(
            candidate,
            screen.WorkingArea,
            RenderScaling,
            petScale,
            chatExpanded: viewportMode == DesktopPetViewportMode.ChatExpanded,
            expandRight: expandRight,
            viewportMode: viewportMode);
    }

    private void UpdateStarDraftState()
    {
        _motion.HasDraftToSend = HasDraftToSend;
        UpdateStarTooltip();
    }

    private void UpdateStarTooltip()
    {
        var tip = _motion.Mode == DesktopPetMode.BowIdle
            ? "点四角星展开输入条 · 点蝶翼互动 · 双击戳一戳"
            : (HasDraftToSend
                ? (_replyBusy ? "点击黄色四角星追加发送消息（Enter）" : "点击黄色四角星发送消息（Enter）")
                : (_replyBusy ? "点击黄色四角星停止当前回复（Esc）" : "点击黄色四角星收起为蝴蝶结（Esc）"));
        ToolTip.SetTip(_bowControl.VisualControl, tip);
    }

    private void SetComposerTextProgrammatically(string text)
    {
        _suppressTypingMotion = true;
        try
        {
            _composerBox.Text = text;
            _lastComposerLength = text.Length;
            _pasteKeyPending = false;
        }
        finally
        {
            _suppressTypingMotion = false;
        }
        UpdateStarDraftState();
    }

    private void Composer_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property != TextBox.TextProperty) return;
        var text = _composerBox.Text ?? "";
        var newLen = text.Length;
        var delta = newLen - _lastComposerLength;
        _lastComposerLength = newLen;
        UpdateStarDraftState();

        if (_suppressTypingMotion || _motion.Mode != DesktopPetMode.ChatOpen || delta == 0)
            return;

        if (delta >= 8 || (_pasteKeyPending && delta >= 4))
        {
            _pasteKeyPending = false;
            _motion.TriggerBulkPaste(delta);
            _sound.Play(DesktopPetSoundEffect.BulkPaste);
        }
        else if (delta > 0)
        {
            _pasteKeyPending = false;
            _motion.TriggerTypingInput(delta);
            _sound.Play(DesktopPetSoundEffect.TypingInput);
        }
        else
        {
            _pasteKeyPending = false;
            _motion.TriggerTypingDelete(-delta);
            _sound.Play(DesktopPetSoundEffect.TypingDelete);
        }
        UpdateFrameTimerPace();
    }

    // ---- Animation & Fail-Safe Mouse Lease Loops ----

    private void FrameTimer_Tick(object? sender, EventArgs e)
    {
        var nowSec = _clock.Elapsed.TotalSeconds;
        var dt = nowSec - _lastClockSeconds;
        _lastClockSeconds = nowSec;
        _motion.Advance(dt);

        var slideDir = ExpandRight ? -1.0 : 1.0;

        // 1. Thick Black Headband Input Bar slides LEFT (or RIGHT when configured!) from behind the giant yellow star
        var slide = _motion.ChatSlideProgress;
        var showChat = slide > 0.015;
        if (_inputBarClipHost.IsVisible != showChat)
            _inputBarClipHost.IsVisible = showChat;
        if (showChat)
        {
            _inputBarSlide.X = slideDir * DesktopPetGeometry.InputBarRect.Width * (1.0 - Math.Clamp(slide, 0, 1));
            _inputBarCard.Opacity = Math.Clamp(slide * 1.4, 0, 1);
            _inputBarClipHost.IsHitTestVisible = slide > 0.25;
        }

        // 2. Transparent Floating Bubbles drift smoothly upward above the thick black bar
        var showBubbles = showChat && !_stickerTrayOpen;
        if (_floatingBubblesHost.IsVisible != showBubbles)
            _floatingBubblesHost.IsVisible = showBubbles;
        if (showBubbles)
        {
            var bubbleT = Math.Clamp((slide - 0.15) / 0.85, 0, 1);
            _floatingBubblesHost.Opacity = bubbleT;
            _bubblesSlide.Y = 14.0 * (1.0 - bubbleT);
            _floatingBubblesHost.IsHitTestVisible = bubbleT > 0.35;
        }

        // 3. Staged attachments strip floats cleanly right above the thick black bar
        var showAttachments = showChat && _attachments.Count > 0 && !_stickerTrayOpen;
        if (_attachmentsHost.IsVisible != showAttachments)
        {
            _attachmentsHost.IsVisible = showAttachments;
            UpdateFloatingSkyBottomOffset();
        }

        // 4. Folded-mode reaction toast slides smoothly out to the active side of the bow
        var toastT = _motion.ToastProgress;
        var showToast = toastT > 0.015 && _motion.Mode == DesktopPetMode.BowIdle;
        if (_toastClipHost.IsVisible != showToast)
            _toastClipHost.IsVisible = showToast;
        if (showToast)
        {
            _toastSlide.X = slideDir * DesktopPetGeometry.ToastRect.Width * (1.0 - toastT);
            _toastCard.Opacity = Math.Clamp(toastT * 1.3, 0, 1);
            _toastClipHost.IsHitTestVisible = toastT > 0.25;
        }

        // 5. Hover orbital quick action buttons
        var hover = _motion.HoverProgress;
        _quickActionsBar.Opacity = hover;
        _quickActionsSlide.Y = -8.0 * (1.0 - hover);
        _quickActionsBar.IsHitTestVisible = hover > 0.35 && _motion.Mode == DesktopPetMode.BowIdle;

        // 6. Dynamically shrink or expand the physical HWND viewport once slide/toast transitions finish
        SyncViewportMode();

        _bowControl.InvalidateVisual();
        UpdateFrameTimerPace();
    }

    private void UpdateFrameTimerPace()
    {
        var intervalMs = _motion.RecommendedFrameIntervalMs(IsVisible);
        if (intervalMs <= 0)
        {
            _frameTimer.Stop();
            return;
        }
        if (_bowControl.PreferredFrameIntervalMs is { } stageInterval && stageInterval > 0)
            intervalMs = Math.Min(intervalMs, stageInterval);
        var target = TimeSpan.FromMilliseconds(intervalMs);
        if (_frameTimer.Interval != target)
            _frameTimer.Interval = target;
    }

    private void MouseLeaseTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        var now = DateTimeOffset.UtcNow;
        var overPetPart = false;
        var overOverlayPart = false;

        if (DesktopPetWin32.TryGetCursorScreenPosition(out var px, out var py))
        {
            var logical = DesktopPetGeometry.ScreenPixelToLogical(
                px, py, Position, RenderScaling, _viewportScale, DesktopPetViewportMode.CompactIdle, _viewportExpandRight);
            var hit = DesktopPetGeometry.HitTest(
                logical.X,
                logical.Y,
                _motion.Mode,
                _motion.ChatSlideProgress,
                quickActionsVisible: _motion.IsHovered || _motion.HoverProgress > 0.25,
                toastVisible: _motion.IsToastVisible,
                activeBubblesHeight: _actualBubblesHeight,
                attachmentStripVisible: _attachments.Count > 0 && !_stickerTrayOpen,
                stickerTrayVisible: _stickerTrayOpen,
                dragFileOver: _dragFileOver,
                expandRight: ExpandRight);
            overPetPart = hit is DesktopPetHitZone.Star or DesktopPetHitZone.Bow or DesktopPetHitZone.QuickActions;
            overOverlayPart = hit is DesktopPetHitZone.InputBar
                or DesktopPetHitZone.FloatingBubbles
                or DesktopPetHitZone.AttachmentStrip
                or DesktopPetHitZone.StickerTray
                or DesktopPetHitZone.ToastBubble;
            _motion.IsHovered = overPetPart;
        }

        _mouseLease.IsDragging = _motion.IsDragging || _draggingBar;
        _mouseLease.IsMenuOpen = _menuOpen || _stickerTrayOpen;
        _mouseLease.IsFileDragOver = _dragFileOver;
        _mouseLease.UpdatePointerHit(overPetPart || overOverlayPart, now);

        var basePassThrough = _mouseLease.ShouldPassThrough(now);

        // When cursor enters the input bar / bubbles / toast (including the overlap strip right next to the star),
        // pass through the compact pet HWND immediately so clicks land cleanly on the overlay composer!
        var petPassThrough = _mouseLease.ClickThroughLocked ||
                             (!_motion.IsDragging && !_pointerDownOnPet && !_menuOpen &&
                              !overPetPart && (overOverlayPart || (!_dragFileOver && basePassThrough)));
        var overlayPassThrough = !_overlayWindow.IsVisible || _mouseLease.ClickThroughLocked ||
                                 (!_draggingBar && !_dragFileOver && !_stickerTrayOpen &&
                                  !overOverlayPart && !overPetPart && basePassThrough);

        ApplyOsClickThrough(petPassThrough);
        ApplyOverlayOsClickThrough(overlayPassThrough);
    }

    private void ApplyOsClickThrough(bool passThrough)
    {
        if (_lastClickThroughState == passThrough) return;
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        DesktopPetWin32.SetClickThrough(hwnd, passThrough);
        _lastClickThroughState = passThrough;
    }

    private void ApplyOverlayOsClickThrough(bool passThrough)
    {
        if (!_overlayWindow.IsVisible) return;
        if (_overlayLastClickThroughState == passThrough) return;
        var hwnd = _overlayWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        DesktopPetWin32.SetClickThrough(hwnd, passThrough);
        _overlayLastClickThroughState = passThrough;
    }

    // ---- Drag-and-Drop Files into Desktop Pet ----

    private void Window_DragOver(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618
        var files = e.Data.GetFiles();
#pragma warning restore CS0618
        var hasFiles = files is not null && files.Any(item => item.TryGetLocalPath() is not null);
        if (!hasFiles)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        if (!_dragFileOver)
        {
            _dragFileOver = true;
            _dropCuePill.IsVisible = true;
            if (_motion.Mode != DesktopPetMode.ChatOpen)
                SetChatExpanded(true);
            SetStickerTrayOpen(false);
        }
    }

    private void Window_DragLeave(object? sender, DragEventArgs e)
    {
        _dragFileOver = false;
        _dropCuePill.IsVisible = false;
    }

    private async void Window_Drop(object? sender, DragEventArgs e)
    {
        _dragFileOver = false;
        _dropCuePill.IsVisible = false;
#pragma warning disable CS0618
        var files = e.Data.GetFiles()?.ToArray() ?? [];
#pragma warning restore CS0618
        if (files.Length == 0) return;

        e.Handled = true;
        if (_motion.Mode != DesktopPetMode.ChatOpen)
            SetChatExpanded(true);
        await StageFilesAsync(files);
    }

    private async Task PickAttachmentsAsync()
    {
        var storage = TopLevel.GetTopLevel(_overlayWindow.IsVisible ? _overlayWindow : this)?.StorageProvider;
        if (storage is null) return;
        _menuOpen = true;
        try
        {
            var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要发给普莱的图片或文件",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("支持的图片与文档")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.txt", "*.md", "*.csv", "*.docx"]
                    }
                ]
            });
            if (picked.Count > 0)
                await StageFilesAsync(picked);
        }
        finally
        {
            _menuOpen = false;
        }
    }

    private async Task StageFilesAsync(IReadOnlyList<IStorageItem> items)
    {
        if (_uploadingFiles) return;
        _uploadingFiles = true;
        ShowFloatingNotice("正在添加附件…", 3.0);
        try
        {
            if (_mediaPolicy is null)
            {
                try { _mediaPolicy = await _api.GetMediaPolicyAsync(); }
                catch { _mediaPolicy = null; }
            }

            var maxAttachments = _mediaPolicy?.MaximumAttachmentsPerTurn ?? 4;
            var added = 0;
            foreach (var item in items)
            {
                var path = item.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                var ext = Path.GetExtension(path);
                if (!SupportedDropExtensions.Contains(ext))
                {
                    ShowFloatingNotice($"暂不支持 {ext} 格式文件", 3.5);
                    continue;
                }
                if (_attachments.Count >= maxAttachments)
                {
                    ShowFloatingNotice($"单条消息最多附带 {maxAttachments} 个文件", 3.5);
                    break;
                }

                await using var stream = File.OpenRead(path);
                var mime = ResolveMimeType(path);
                var uploaded = await _api.UploadAsync(stream, Path.GetFileName(path), mime);
                DecodedImageAsset? preview = null;
                if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var bytes = await File.ReadAllBytesAsync(path);
                        preview = await Task.Run(() => DecodedImageAsset.Decode(bytes, maxAnimatedEdgePx: 128));
                    }
                    catch { }
                }
                _attachments.Add(new StagedPetAttachment(uploaded, preview));
                added++;
            }

            RebuildAttachmentsStrip();
            if (added > 0)
            {
                _motion.TriggerBulkPaste(12);
                _sound.Play(DesktopPetSoundEffect.BulkPaste);
                ShowFloatingNotice($"已放好 {added} 个附件，点黄色四角星或按 Enter 发送", 3.4);
                FocusComposer();
            }
        }
        catch (Exception ex)
        {
            ShowFloatingNotice(NoticeContentFactory.StatusText(ex), 4.0);
        }
        finally
        {
            _uploadingFiles = false;
        }
    }

    private void RebuildAttachmentsStrip()
    {
        _attachmentsPanel.Children.Clear();
        foreach (var staged in _attachments.ToArray())
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center
            };
            if (staged.Preview is not null)
            {
                var previewImg = new Image { Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapInterpolationMode(previewImg, BitmapInterpolationMode.MediumQuality);
                AnimatedImagePlayer.Bind(previewImg, staged.Preview);
                row.Children.Add(new Border
                {
                    Width = 22, Height = 22, CornerRadius = new CornerRadius(5), ClipToBounds = true,
                    BorderBrush = OutlinePlum, BorderThickness = new Thickness(1.5),
                    Child = previewImg
                });
            }
            row.Children.Add(new TextBlock
            {
                Text = staged.Asset.Name,
                Foreground = BubbleInkText,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                MaxWidth = 128,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            var removeBtn = new Button
            {
                Content = "×",
                Width = 18, Height = 18, MinHeight = 18, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                Background = OutlinePlum,
                Foreground = Brushes.White,
                FontSize = 11, FontWeight = FontWeight.Bold,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            removeBtn.Click += (_, _) =>
            {
                _attachments.Remove(staged);
                staged.Preview?.Dispose();
                RebuildAttachmentsStrip();
            };
            row.Children.Add(removeBtn);

            _attachmentsPanel.Children.Add(new Border
            {
                Background = ChipSurface,
                BorderBrush = OutlinePlum,
                BorderThickness = new Thickness(2.4),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(8, 3),
                Margin = new Thickness(0, 0, 6, 4),
                Child = row
            });
        }

        _attachmentsHost.IsVisible = _motion.Mode == DesktopPetMode.ChatOpen && _attachments.Count > 0 && !_stickerTrayOpen;
        UpdateStarDraftState();
        UpdateFloatingSkyBottomOffset();
        RebuildFloatingBubbles();
    }

    private void UpdateFloatingSkyBottomOffset()
    {
        var hasAttachments = _attachments.Count > 0 && !_stickerTrayOpen;
        var height = hasAttachments
            ? DesktopPetGeometry.AttachmentStripRect.Y - DesktopPetGeometry.FloatingBubblesMaxRect.Y - 6
            : DesktopPetGeometry.FloatingBubblesMaxRect.Height;
        _floatingBubblesHost.Height = Math.Max(140, height);
    }

    // ---- Quick Floating Sticker Picker ----

    private async Task ToggleStickerTrayAsync()
    {
        if (_stickerTrayOpen)
        {
            SetStickerTrayOpen(false);
            return;
        }
        SetStickerTrayOpen(true);
        await LoadStickersAsync();
    }

    private void SetStickerTrayOpen(bool open)
    {
        if (_stickerTrayOpen == open) return;
        _stickerTrayOpen = open;
        _stickerTrayHost.IsVisible = open;
        _stickerButton.Classes.Set("active", open);
        if (open) _sound.Play(DesktopPetSoundEffect.SoftClick);
        if (open) _floatingBubblesHost.IsVisible = false;
        else if (_motion.Mode == DesktopPetMode.ChatOpen) _floatingBubblesHost.IsVisible = true;
    }

    private async Task LoadStickersAsync()
    {
        _stickerStatusText.Text = "正在读取表情…";
        _stickerStatusText.IsVisible = true;
        _stickerGrid.Children.Clear();
        try
        {
            var all = (await _api.GetStickersAsync()).Where(s => s.Enabled).ToArray();
            _stickers.Clear();
            _stickers.AddRange(all);
            RenderStickerGrid();
        }
        catch (Exception ex)
        {
            _stickerStatusText.Text = NoticeContentFactory.StatusText(ex);
            _stickerStatusText.IsVisible = true;
        }
    }

    private void RenderStickerGrid()
    {
        var charName = _character?.Name?.Trim();
        _stickerTabBuiltIn.Content = string.IsNullOrWhiteSpace(charName) ? "普莱" : charName;
        _stickerTabAll.Classes.Set("active", _stickerFilter == StickerFilterMode.All);
        _stickerTabBuiltIn.Classes.Set("active", _stickerFilter == StickerFilterMode.BuiltIn);
        _stickerTabUser.Classes.Set("active", _stickerFilter == StickerFilterMode.User);

        _stickerGrid.Children.Clear();
        var filtered = _stickers.Where(item =>
            _stickerFilter == StickerFilterMode.All ||
            (_stickerFilter == StickerFilterMode.BuiltIn && item.Source == StickerSource.BuiltIn &&
             (string.IsNullOrWhiteSpace(charName) ||
              string.Equals(Pry.Core.Expression.StickerCatalog.NormalizePackName(item.Pack, item.Source), charName, StringComparison.OrdinalIgnoreCase) ||
              !_stickers.Any(s => s.Source == StickerSource.BuiltIn && string.Equals(Pry.Core.Expression.StickerCatalog.NormalizePackName(s.Pack, s.Source), charName, StringComparison.OrdinalIgnoreCase)))) ||
            (_stickerFilter == StickerFilterMode.User && item.Source == StickerSource.User)).ToArray();

        if (filtered.Length == 0)
        {
            _stickerStatusText.Text = "这一类还没有可用表情，可在主窗口表情管理里导入";
            _stickerStatusText.IsVisible = true;
            return;
        }

        _stickerStatusText.IsVisible = false;
        foreach (var sticker in filtered)
        {
            var img = new Image { Width = 62, Height = 62, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            var btn = new Button
            {
                Classes = { "pet-sticker-tile" },
                Width = 76, Height = 76,
                Margin = new Thickness(3),
                Padding = new Thickness(5),
                CornerRadius = new CornerRadius(12),
                Background = BarSurfaceHover,
                BorderBrush = OutlinePlum,
                BorderThickness = new Thickness(2),
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = img
            };
            ToolTip.SetTip(btn, string.IsNullOrWhiteSpace(sticker.Name) ? "发送表情" : sticker.Name);
            btn.Click += async (_, _) =>
            {
                SetStickerTrayOpen(false);
                await SendStickerAsync(sticker.Id);
            };
            _stickerGrid.Children.Add(btn);
            _ = LoadImageIntoAsync(img, sticker.ContentUrl);
        }
    }

    private async Task SendStickerAsync(string stickerId)
    {
        if (_sendingTurn || _stoppingTurn) return;
        if (_conversationId is null) await SyncInitialContextAsync();
        if (_conversationId is not { } room) return;

        var wasAlreadyBusy = _replyBusy;
        _sendingTurn = true;
        var revision = _roomRevision;
        try
        {
            _motion.TriggerStarSendBurst();
            _sound.Play(DesktopPetSoundEffect.SendMessage);
            SetReplyBusy(true);
            await _api.SubmitTurnAsync(room, new SubmitTurnRequest("", stickerId, false));
            _syncBus?.PublishTurnSubmitted(room);
            await ReloadMessagesAsync(room, revision, popToastIfFolded: false);
        }
        catch (Exception ex)
        {
            SetReplyBusy(wasAlreadyBusy);
            ShowFloatingNotice(NoticeContentFactory.StatusText(ex), 3.8);
        }
        finally
        {
            _sendingTurn = false;
        }
    }

    // ---- Whole-Bubble Transparent Floating Timeline (NO Harsh Clip Cut!) ----

    private void FloatingBubbles_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_recentMessages.Count <= 1) return;
        var delta = e.Delta.Y > 0 ? 1 : (e.Delta.Y < 0 ? -1 : 0);
        if (delta == 0) return;

        var maxOffset = Math.Max(0, _recentMessages.Count - 1);
        var next = Math.Clamp(_bubbleScrollOffset + delta, 0, maxOffset);
        if (next == _bubbleScrollOffset) return;
        _bubbleScrollOffset = next;
        e.Handled = true;
        RebuildFloatingBubbles();
    }

    private void RebuildFloatingBubbles()
    {
        _floatingBubblesStack.Children.Clear();
        var visiblePool = _recentMessages.Where(m => m.Role != ChatRole.System).ToArray();
        if (visiblePool.Length == 0)
        {
            _actualBubblesHeight = _replyBusy || _statusNoticePill.IsVisible ? 44 : 0;
            _backToLatestPill.IsVisible = false;
            _floatingBubblesHost.OpacityMask = null;
            return;
        }

        var availableSky = _floatingBubblesHost.Height
                           - (_replyBusy ? 42 : 0)
                           - (_statusNoticePill.IsVisible ? 30 : 0)
                           - (_bubbleScrollOffset > 0 ? 30 : 0)
                           - 6;

        var estimated = visiblePool.Select(m => DesktopPetBubbleLayout.EstimateBubbleHeight(
            m.Content,
            hasImage: string.IsNullOrWhiteSpace(m.StickerId) && !string.IsNullOrWhiteSpace(m.ImagePath),
            hasSticker: !string.IsNullOrWhiteSpace(m.StickerId))).ToArray();

        var (startIdx, count, needsFeather) = DesktopPetBubbleLayout.SelectWholeWindow(
            estimated,
            Math.Max(80, availableSky),
            _bubbleScrollOffset,
            DesktopPetBubbleLayout.DefaultMaxVisibleBubbles,
            bubbleSpacing: 8.0);

        double accumulatedHeight = 0;
        for (var i = 0; i < count; i++)
        {
            var msg = visiblePool[startIdx + i];
            var indexFromBottom = count - 1 - i;
            var visual = DesktopPetBubbleLayout.ComputeVisual(indexFromBottom);
            var bubble = BuildFloatingBubble(msg, visual);
            _floatingBubblesStack.Children.Add(bubble);
            accumulatedHeight += estimated[startIdx + i] + (i > 0 ? 8.0 : 0);
        }

        _floatingBubblesHost.OpacityMask = needsFeather ? SoftTopFeatherMask : null;
        _backToLatestPill.IsVisible = _bubbleScrollOffset > 0;
        _actualBubblesHeight = Math.Min(
            _floatingBubblesHost.Height,
            accumulatedHeight + (_replyBusy ? 44 : 0) + (_statusNoticePill.IsVisible ? 32 : 0) + (_bubbleScrollOffset > 0 ? 32 : 0) + 12);
    }

    private Control BuildFloatingBubble(ChatMessage msg, FloatingBubbleVisual visual)
    {
        var isUser = msg.Role == ChatRole.User;
        var isSticker = !string.IsNullOrWhiteSpace(msg.StickerId);
        var stickerUrl = isSticker ? _stickers.FirstOrDefault(s => s.Id == msg.StickerId)?.ContentUrl : null;
        var imageUrl = !isSticker ? msg.ImagePath : null;
        var hasSticker = !string.IsNullOrWhiteSpace(stickerUrl);
        var hasImage = !string.IsNullOrWhiteSpace(imageUrl);
        var text = msg.Content?.Trim() ?? "";

        var contentStack = new StackPanel { Spacing = 5 };
        if (hasSticker)
        {
            var img = new Image { Width = 72, Height = 72, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            contentStack.Children.Add(img);
            _ = LoadImageIntoAsync(img, stickerUrl!);
        }
        if (hasImage)
        {
            var img = new Image { MaxWidth = 160, MaxHeight = 112, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            contentStack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10), ClipToBounds = true,
                BorderBrush = OutlinePlum, BorderThickness = new Thickness(2),
                Child = img
            });
            _ = LoadImageIntoAsync(img, imageUrl!);
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = text,
                Foreground = isUser ? Brushes.White : BubbleInkText,
                FontSize = 12.5,
                LineHeight = 18.5,
                FontWeight = FontWeight.Medium,
                TextWrapping = TextWrapping.Wrap
            });
        }
        else if (!hasSticker && !hasImage)
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = !string.IsNullOrWhiteSpace(msg.StickerId) ? "[表情]" : "[附件]",
                Foreground = isUser ? Brushes.White : BubbleInkText,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
        }

        return new Border
        {
            MaxWidth = 296,
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = hasSticker && string.IsNullOrWhiteSpace(text) && !hasImage
                ? Brushes.Transparent
                : (isUser ? BowBlueFlat : BubblePryWhite),
            BorderBrush = hasSticker && string.IsNullOrWhiteSpace(text) && !hasImage
                ? Brushes.Transparent
                : OutlinePlum,
            BorderThickness = new Thickness(hasSticker && string.IsNullOrWhiteSpace(text) && !hasImage ? 0 : 3.0),
            CornerRadius = isUser ? new CornerRadius(16, 16, 5, 16) : new CornerRadius(16, 16, 16, 5),
            Padding = hasSticker && string.IsNullOrWhiteSpace(text) && !hasImage
                ? new Thickness(2)
                : new Thickness(12, 7),
            Opacity = visual.Opacity,
            Child = contentStack
        };
    }

    private async Task LoadImageIntoAsync(Image target, string relativeUrl)
    {
        if (_bitmaps.TryGetMedia(relativeUrl, out var cached) && cached is not null)
        {
            AnimatedImagePlayer.Bind(target, cached);
            return;
        }
        var loaded = await _bitmaps.GetMediaAsync(relativeUrl);
        if (loaded is null || _disposed) return;
        await Dispatcher.UIThread.InvokeAsync(() => AnimatedImagePlayer.Bind(target, loaded));
    }

    // ---- Bow & Integrated Star Send/Stop/Collapse Pointer Interactions ----

    private void Bow_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_bowControl.VisualControl);
        if (point.Properties.IsRightButtonPressed)
        {
            e.Handled = true;
            OpenContextMenu();
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;

        var zone = _bowControl.HitTestLocal(e.GetPosition(_bowControl.VisualControl));
        if (zone == DesktopPetHitZone.None) return;

        e.Handled = true;
        _pointerDownOnPet = true;
        _dragMoved = false;
        _pointerDownZone = zone;
        _dragStartWindowPos = Position;
        if (!DesktopPetWin32.TryGetCursorScreenPosition(out var sx, out var sy))
        {
            var screenPt = this.PointToScreen(e.GetPosition(this));
            sx = screenPt.X; sy = screenPt.Y;
        }
        _dragStartScreenPx = _lastDragScreenPx = new PixelPoint(sx, sy);
        _lastDragSeconds = _clock.Elapsed.TotalSeconds;
        e.Pointer.Capture(_bowControl.VisualControl);
    }

    private void Bow_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_pointerDownOnPet) return;
        if (!DesktopPetWin32.TryGetCursorScreenPosition(out var sx, out var sy))
        {
            var screenPt = this.PointToScreen(e.GetPosition(this));
            sx = screenPt.X; sy = screenPt.Y;
        }

        var totalDx = sx - _dragStartScreenPx.X;
        var totalDy = sy - _dragStartScreenPx.Y;
        if (!_dragMoved && (totalDx * totalDx + totalDy * totalDy) > 25)
        {
            _dragMoved = true;
            CancelBowTapDelay();
            _motion.BeginDrag();
            _preExpandCompactPosition = null;
        }

        if (!_dragMoved) return;
        var nowSec = _clock.Elapsed.TotalSeconds;
        var dt = nowSec - _lastDragSeconds;
        var stepDx = sx - _lastDragScreenPx.X;
        var stepDy = sy - _lastDragScreenPx.Y;
        _lastDragScreenPx = new PixelPoint(sx, sy);
        _lastDragSeconds = nowSec;

        var targetPos = new PixelPoint(_dragStartWindowPos.X + totalDx, _dragStartWindowPos.Y + totalDy);
        MovePetAndOverlay(targetPos);
        _motion.UpdateDragDelta(stepDx / RenderScaling, stepDy / RenderScaling, dt);
    }

    private void Bow_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pointerDownOnPet) return;
        _pointerDownOnPet = false;
        e.Pointer.Capture(null);

        if (_dragMoved)
        {
            _dragMoved = false;
            _motion.EndDrag();
            SyncViewportMode();
            return;
        }

        // Integrated Yellow 4-Pointed Star click behavior:
        // - BowIdle -> expand black input bar!
        // - ChatOpen + has text/attachments -> SEND / APPEND follow-up message (even while replying)!
        // - ChatOpen + empty + generating -> stop current reply!
        // - ChatOpen + empty + idle -> collapse back into the blue bow!
        if (_pointerDownZone == DesktopPetHitZone.Star || _motion.Mode == DesktopPetMode.ChatOpen)
        {
            CancelBowTapDelay();
            if (_motion.Mode == DesktopPetMode.BowIdle)
            {
                SetChatExpanded(true);
            }
            else if (HasDraftToSend)
            {
                _ = SendCurrentMessageAsync();
            }
            else if (_replyBusy)
            {
                _ = StopReplyAsync();
            }
            else
            {
                SetChatExpanded(false);
            }
            return;
        }

        if (_pointerDownZone == DesktopPetHitZone.Bow)
        {
            if (_bowTapCts is not null)
            {
                CancelBowTapDelay();
                _ = TriggerPokeInteractionAsync();
                return;
            }

            var twirled = _motion.TriggerBowPlayfulTap();
            _sound.Play(twirled ? DesktopPetSoundEffect.BowTwirl : DesktopPetSoundEffect.BowTap);
            if (twirled)
                ShowMiniToast(_character?.Name ?? "普莱", "转了个蝴蝶结圈圈 ✨（点中间四角星开始聊天）", 3.6);

            var cts = _bowTapCts = new CancellationTokenSource();
            _ = ClearBowDoubleTapWindowAsync(cts);
        }
    }

    private async Task ClearBowDoubleTapWindowAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(290, cts.Token);
            if (_bowTapCts == cts) _bowTapCts = null;
        }
        catch (OperationCanceledException) { }
        finally { cts.Dispose(); }
    }

    private void CancelBowTapDelay()
    {
        _bowTapCts?.Cancel();
        _bowTapCts = null;
    }

    // ---- Dragging Window from Thick Black Input Bar ----

    private void InputBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(_overlayWindow).Properties.IsRightButtonPressed)
        {
            e.Handled = true;
            OpenContextMenu();
            return;
        }
        if (!e.GetCurrentPoint(_overlayWindow).Properties.IsLeftButtonPressed) return;
        if (IsInteractiveInputChild(e.Source)) return;

        _draggingBar = true;
        _preExpandCompactPosition = null;
        _barDragStartWindow = Position;
        if (!DesktopPetWin32.TryGetCursorScreenPosition(out var sx, out var sy))
        {
            var p = _overlayWindow.PointToScreen(e.GetPosition(_overlayWindow));
            sx = p.X; sy = p.Y;
        }
        _barDragStartScreen = new PixelPoint(sx, sy);
        if (sender is InputElement el) e.Pointer.Capture(el);
        e.Handled = true;
    }

    private void InputBar_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingBar) return;
        if (!DesktopPetWin32.TryGetCursorScreenPosition(out var sx, out var sy))
        {
            var p = _overlayWindow.PointToScreen(e.GetPosition(_overlayWindow));
            sx = p.X; sy = p.Y;
        }
        var target = new PixelPoint(
            _barDragStartWindow.X + (sx - _barDragStartScreen.X),
            _barDragStartWindow.Y + (sy - _barDragStartScreen.Y));
        MovePetAndOverlay(target);
    }

    private void InputBar_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_draggingBar) return;
        _draggingBar = false;
        e.Pointer.Capture(null);
        SyncViewportMode();
    }

    private static bool IsInteractiveInputChild(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.Parent as Visual)
            if (visual is TextBox or Button) return true;
        return false;
    }

    // ---- Context Menu & Character Interactions ----

    private void OpenContextMenu()
    {
        var toggleChat = new MenuItem
        {
            Header = _motion.Mode == DesktopPetMode.ChatOpen ? "收起为猫耳蝴蝶结" : "展开黑色输入框"
        };
        toggleChat.Click += (_, _) => SetChatExpanded(_motion.Mode != DesktopPetMode.ChatOpen);

        var pokeItem = new MenuItem { Header = "戳一戳普莱 ✨" };
        pokeItem.Click += async (_, _) => await TriggerPokeInteractionAsync();

        var actionsItem = new MenuItem { Header = "更多角色互动动作…" };
        actionsItem.Click += (_, _) => _ = OpenInteractionMenuAsync();

        var twirlItem = new MenuItem { Header = "旋转蝴蝶结 ✨" };
        twirlItem.Click += (_, _) =>
        {
            _motion.TriggerBowPlayfulTap();
            _motion.TriggerBowPlayfulTap();
            _motion.TriggerBowPlayfulTap();
            _sound.Play(DesktopPetSoundEffect.BowTwirl);
        };

        var openMain = new MenuItem { Header = "打开完整主窗口" };
        openMain.Click += (_, _) => OpenMainWindowRequested?.Invoke();

        var dirItem = new MenuItem
        {
            Header = ExpandRight ? "展开方向：向右（点此切换为向左）" : "展开方向：向左（点此切换为向右）"
        };
        dirItem.Click += async (_, _) =>
        {
            var nextDir = ExpandRight ? null : "right";
            await UpdatePetPreferenceAsync(_preferences with { ExpandDirection = nextDir });
        };

        var topmostItem = new MenuItem { Header = _preferences.AlwaysOnTop ? "✓ 始终置顶" : "始终置顶" };
        topmostItem.Click += async (_, _) => await UpdatePetPreferenceAsync(_preferences with { AlwaysOnTop = !_preferences.AlwaysOnTop });

        var soundItem = new MenuItem { Header = _preferences.IsSoundEnabled ? "✓ 交互音效" : "交互音效" };
        soundItem.Click += async (_, _) =>
        {
            var nextSound = !_preferences.IsSoundEnabled;
            await UpdatePetPreferenceAsync(_preferences with { SoundEnabled = nextSound ? null : false });
            if (nextSound) _sound.Play(DesktopPetSoundEffect.BowTap);
        };

        var lockItem = new MenuItem { Header = _mouseLease.ClickThroughLocked ? "✓ 穿透锁定（托盘可解除）" : "穿透锁定（忽略鼠标点击）" };
        lockItem.Click += (_, _) => SetClickThroughLocked(!_mouseLease.ClickThroughLocked);

        var scaleMenu = new MenuItem { Header = $"桌宠缩放（{Math.Round(_preferences.Scale * 100)}%）" };
        foreach (var ratio in new[] { 0.75, 1.0, 1.25, 1.5, 2.0 })
        {
            var r = ratio;
            var item = new MenuItem { Header = $"{Math.Round(r * 100)}%" + (Math.Abs(_preferences.Scale - r) < 0.05 ? "  ✓" : "") };
            item.Click += async (_, _) => await UpdatePetPreferenceAsync(_preferences with { Scale = r });
            scaleMenu.Items.Add(item);
        }

        var petSwitchMenu = new MenuItem { Header = "切换桌宠外观" };
        foreach (var descriptor in _registry.GetAllDescriptors())
        {
            var d = descriptor;
            var activeMark = string.Equals(d.Id, _activePetId, StringComparison.OrdinalIgnoreCase) ? "  ✓" : "";
            var tag = d.IsBuiltIn ? "" : " [自定义]";
            var item = new MenuItem { Header = $"{d.Name}{tag}{activeMark}" };
            item.Click += async (_, _) =>
            {
                var nextId = string.Equals(d.Id, DesktopPetRegistry.DefaultPetId, StringComparison.OrdinalIgnoreCase) ? null : d.Id;
                await UpdatePetPreferenceAsync(_preferences with { PetId = nextId });
            };
            petSwitchMenu.Items.Add(item);
        }
        var reloadPacksItem = new MenuItem { Header = "↻ 重新扫描自定义桌宠包" };
        reloadPacksItem.Click += (_, _) =>
        {
            _registry.ReloadCustomPacks();
            RefreshActivePetProvider();
            ShowFloatingNotice("已重新扫描自定义桌宠目录", 2.8);
        };
        petSwitchMenu.Items.Add(new Separator());
        petSwitchMenu.Items.Add(reloadPacksItem);

        var hideItem = new MenuItem { Header = "暂时隐藏桌宠" };
        hideItem.Click += (_, _) =>
        {
            HidePet();
            HiddenByUser?.Invoke();
        };

        _petContextMenu = new ContextMenu
        {
            ItemsSource = new object[]
            {
                toggleChat, pokeItem, actionsItem, twirlItem,
                new Separator(),
                openMain, petSwitchMenu, dirItem, topmostItem, soundItem, lockItem, scaleMenu,
                new Separator(),
                hideItem
            }
        };
        _petContextMenu.Closed += (_, _) => _menuOpen = false;
        _menuOpen = true;
        _petContextMenu.Open(_bowControl.VisualControl);
    }

    private async Task OpenInteractionMenuAsync()
    {
        if (_conversationId is null) await SyncInitialContextAsync();
        if (_character is null || _conversationId is null) return;

        var panel = new StackPanel { Spacing = 6, Width = 210, Margin = new Thickness(4) };
        panel.Children.Add(new TextBlock
        {
            Text = $"{_character.Name} · 蝴蝶结互动",
            Foreground = StarYellowFlat, FontSize = 12.5, FontWeight = FontWeight.Bold
        });
        panel.Children.Add(new TextBlock { Text = "正在读取互动动作…", Foreground = TextMuted, FontSize = 11.5 });

        var flyout = _interactionFlyout = new Flyout
        {
            Placement = ExpandRight ? PlacementMode.RightEdgeAlignedBottom : PlacementMode.LeftEdgeAlignedBottom,
            Content = new Border
            {
                Background = BarBlackFlat,
                BorderBrush = BarOuterInk,
                BorderThickness = new Thickness(3),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(10),
                Child = panel
            }
        };
        flyout.Closed += (_, _) => _menuOpen = false;
        _menuOpen = true;
        flyout.ShowAt(_bowControl.VisualControl);

        try
        {
            var profile = await _api.GetInteractionProfileAsync(_character.Id);
            if (!flyout.IsOpen) return;
            panel.Children.Clear();
            panel.Children.Add(new TextBlock
            {
                Text = $"{_character.Name} · 蝴蝶结互动",
                Foreground = StarYellowFlat, FontSize = 12.5, FontWeight = FontWeight.Bold,
                Margin = new Thickness(4, 2, 4, 4)
            });

            void AddActionBtn(string id, string label)
            {
                var btn = new Button
                {
                    Content = label,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = BarSurfaceHover,
                    Foreground = TextLight,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(10, 7),
                    FontSize = 12.5
                };
                btn.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await TriggerInteractionAsync(id, label);
                };
                panel.Children.Add(btn);
            }

            AddActionBtn("poke", "✨ 戳一戳");
            foreach (var action in profile.Actions.Where(a => a.Enabled))
                AddActionBtn(action.Id, action.DisplayName);

            var openChat = new Button
            {
                Content = "💬 展开黑色输入条聊天",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent,
                Foreground = StarYellowFlat,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 7),
                FontSize = 12
            };
            openChat.Click += (_, _) => { flyout.Hide(); SetChatExpanded(true); };
            panel.Children.Add(openChat);
        }
        catch (Exception ex)
        {
            panel.Children.Clear();
            panel.Children.Add(new TextBlock
            {
                Text = $"动作读取失败 · {NoticeContentFactory.StatusText(ex)}",
                Foreground = TextMuted, FontSize = 11.5, TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private Task TriggerPokeInteractionAsync() => TriggerInteractionAsync("poke", "戳一戳");

    private async Task TriggerInteractionAsync(string actionId, string label)
    {
        _motion.TriggerPokeBounce();
        _sound.Play(DesktopPetSoundEffect.Poke);
        if (_conversationId is null) await SyncInitialContextAsync();
        if (_interactionBusy || _conversationId is not { } room) return;

        _interactionBusy = true;
        try
        {
            await _api.ExecuteInteractionAsync(room, new ExecuteInteractionRequest(actionId, Guid.NewGuid().ToString("N")));
            await ReloadMessagesAsync(room, _roomRevision, popToastIfFolded: true);
        }
        catch (Exception ex)
        {
            var reason = NoticeContentFactory.StatusText(ex);
            if (_motion.Mode == DesktopPetMode.ChatOpen) ShowFloatingNotice(reason, 3.8);
            else ShowMiniToast(_character?.Name ?? "普莱", reason, 3.8);
        }
        finally
        {
            _interactionBusy = false;
        }
    }

    private async Task UpdatePetPreferenceAsync(DesktopPetPreferences updated)
    {
        ApplyPreferences(updated);
        PreferencesUpdatedByPet?.Invoke(updated);
        try
        {
            await _api.UpdatePreferencesAsync(new UpdateClientPreferencesRequest(
                null, null, null, updated, null, null, null, null));
        }
        catch { }
    }

    // ---- Live Backend Chat & SSE Stream ----

    private async Task SyncInitialContextAsync()
    {
        if (_disposed) return;
        try
        {
            _clientPreferences = await _api.GetPreferencesAsync();
            try { _mediaPolicy = await _api.GetMediaPolicyAsync(); } catch { }
            try
            {
                var stickers = (await _api.GetStickersAsync()).Where(s => s.Enabled).ToArray();
                _stickers.Clear();
                _stickers.AddRange(stickers);
            }
            catch { }

            var characters = await _api.GetCharactersAsync();
            var rooms = await _api.GetConversationsAsync();
            var targetRoom = rooms.FirstOrDefault(r => r.Id == (_conversationId ?? _clientPreferences.ActiveConversationId))
                             ?? rooms.OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
            if (targetRoom is null) return;

            var character = characters.FirstOrDefault(c => c.Id == targetRoom.CharacterId)
                            ?? characters.FirstOrDefault(c => c.Id == _clientPreferences.SelectedCharacterId)
                            ?? characters.FirstOrDefault();
            if (character is not null) _character = character;

            var unread = await _api.GetUnreadSummaryAsync();
            _motion.UnreadCount = unread.TotalUnreadCount;
            await AttachRoomAsync(targetRoom.Id);
        }
        catch
        {
            ShowFloatingNotice("等待本地服务连接…", 3.0);
        }
    }

    private async Task AttachRoomAsync(string roomId)
    {
        var revision = ++_roomRevision;
        CancelEventStream();
        _conversationId = roomId;
        _bubbleScrollOffset = 0;
        _turnStatus.Reset();
        SetReplyBusy(false);

        try
        {
            var runtimeState = await _api.GetConversationRuntimeAsync(roomId);
            if (revision != _roomRevision || _disposed) return;
            var busy = runtimeState.Started && runtimeState.Phase is not (null or "Idle" or "Suspended");
            UpdateTurnState(busy ? runtimeState.Phase : "Idle");
            await ReloadMessagesAsync(roomId, revision, popToastIfFolded: false);
            if (revision != _roomRevision || _disposed) return;
            StartEventStream(roomId, revision);
        }
        catch (Exception ex)
        {
            if (revision == _roomRevision) ShowFloatingNotice(NoticeContentFactory.StatusText(ex), 3.6);
        }
    }

    private async Task SyncAndMarkReadAsync()
    {
        if (_conversationId is null) await SyncInitialContextAsync();
        if (_conversationId is not { } room) return;
        await ReloadMessagesAsync(room, _roomRevision, popToastIfFolded: false);
        await MarkChatVisibleReadAsync();
    }

    private void StartEventStream(string roomId, long revision)
    {
        CancelEventStream();
        _eventCts = new CancellationTokenSource();
        var token = _eventCts.Token;
        _ = Task.Run(async () =>
        {
            var runner = new ConversationEventStreamRunner(
                (after, ct) => _api.ReadEventsAsync(roomId, after, ct));
            new MessengerEventStreamController(roomId, revision, () => _roomRevision, this).Attach(runner);
            try { await runner.RunAsync(token); }
            catch (OperationCanceledException) { }
        }, token);
    }

    private void CancelEventStream()
    {
        _eventCts?.Cancel();
        _eventCts?.Dispose();
        _eventCts = null;
    }

    private void OnBusHistoryUpdated(string roomId, IReadOnlyList<ChatMessage> messages)
    {
        if (_disposed || !string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
        Dispatcher.UIThread.Post(() => ApplyLoadedMessages(messages, popToastIfFolded: false));
    }

    private void OnBusTurnStateChanged(string roomId, string? state, bool isBusy)
    {
        if (_disposed || !string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
        Dispatcher.UIThread.Post(() => UpdateTurnState(state ?? (isBusy ? "ModelThinking" : "Idle"), broadcast: false));
    }

    private async Task ReloadMessagesAsync(string roomId, long revision, bool popToastIfFolded)
    {
        var loadRev = ++_messageLoadRevision;
        IReadOnlyList<ChatMessage> messages;
        try { messages = await _api.GetMessagesAsync(roomId, 30); }
        catch { return; }
        if (loadRev != _messageLoadRevision || revision != _roomRevision || roomId != _conversationId || _disposed)
            return;

        ApplyLoadedMessages(messages, popToastIfFolded);
        _syncBus?.PublishHistory(roomId, messages);

        if (_motion.Mode == DesktopPetMode.ChatOpen && IsVisible)
            await MarkChatVisibleReadAsync(messages.LastOrDefault()?.Id ?? 0);
    }

    private void ApplyLoadedMessages(IReadOnlyList<ChatMessage> messages, bool popToastIfFolded)
    {
        if (_disposed) return;
        var existingLastId = _recentMessages.LastOrDefault()?.Id ?? 0;
        var incomingLastId = messages.LastOrDefault()?.Id ?? 0;
        var countChanged = messages.Count != _recentMessages.Count;
        if (!countChanged && existingLastId == incomingLastId && _recentMessages.Count > 0)
            return;

        _recentMessages.Clear();
        _recentMessages.AddRange(messages.Count > 30 ? messages.Skip(messages.Count - 30) : messages);
        RebuildFloatingBubbles();

        var latestAssistant = _recentMessages.LastOrDefault(m => m.Role == ChatRole.Assistant && (!string.IsNullOrWhiteSpace(m.Content) || !string.IsNullOrWhiteSpace(m.StickerId)));
        if (latestAssistant is not null && latestAssistant.Id > _lastKnownAssistantMessageId)
        {
            var hadPrevious = _lastKnownAssistantMessageId > 0;
            _lastKnownAssistantMessageId = latestAssistant.Id;
            if (hadPrevious || popToastIfFolded)
            {
                _sound.Play(DesktopPetSoundEffect.ReceiveReply);
                if (_motion.Mode == DesktopPetMode.BowIdle)
                {
                    var preview = !string.IsNullOrWhiteSpace(latestAssistant.Content) ? latestAssistant.Content.Trim() : "[发来一个表情]";
                    ShowMiniToast(_character?.Name ?? "普莱", preview, 5.5);
                    _motion.TriggerIncomingMessagePop(5.5);
                }
            }
        }
    }

    private async Task MarkChatVisibleReadAsync(long? throughOverride = null)
    {
        if (_motion.Mode != DesktopPetMode.ChatOpen || !IsVisible || _conversationId is not { } room) return;
        var through = throughOverride ?? _lastKnownAssistantMessageId;
        if (through <= 0 || through <= _acknowledgedReadId) return;
        try
        {
            var result = await _api.MarkConversationReadAsync(room, through);
            _acknowledgedReadId = Math.Max(_acknowledgedReadId, result.LastReadMessageId);
            var unread = await _api.GetUnreadSummaryAsync();
            _motion.UnreadCount = unread.TotalUnreadCount;
            _syncBus?.PublishConversationRead(room);
        }
        catch { }
    }

    private void ShowMiniToast(string title, string text, double seconds)
    {
        _toastTitleText.Text = title;
        _toastBodyText.Text = text;
        _motion.ShowToast(seconds);
        SyncViewportMode(allowShrink: false);
        UpdateFrameTimerPace();
    }

    private void ShowFloatingNotice(string text, double seconds)
    {
        _noticeCts?.Cancel();
        _noticeCts?.Dispose();
        _noticeCts = new CancellationTokenSource();
        var token = _noticeCts.Token;

        _statusNoticeText.Text = text;
        _statusNoticePill.IsVisible = true;
        RebuildFloatingBubbles();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        _statusNoticePill.IsVisible = false;
                        RebuildFloatingBubbles();
                    }
                });
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private async Task SendCurrentMessageAsync(bool immediate = false)
    {
        if (_sendingTurn || _stoppingTurn) return;
        if (_conversationId is null) await SyncInitialContextAsync();
        if (_conversationId is not { } room) return;

        var raw = _composerBox.Text ?? "";
        var trimmed = raw.Trim();
        var staged = _attachments.ToArray();
        if (trimmed.Length == 0 && staged.Length == 0) return;

        var wasAlreadyBusy = _replyBusy;
        _sendingTurn = true;
        _motion.TriggerStarSendBurst();
        _sound.Play(DesktopPetSoundEffect.SendMessage);
        SetComposerTextProgrammatically("");
        _attachments.Clear();
        RebuildAttachmentsStrip();
        _bubbleScrollOffset = 0;

        var revision = _roomRevision;
        try
        {
            SetReplyBusy(true);
            await _api.SubmitTurnAsync(room, new SubmitTurnRequest(
                trimmed, null, immediate,
                AttachmentIds: staged.Length == 0 ? null : staged.Select(a => a.Asset.Id).ToArray()));
            _syncBus?.PublishTurnSubmitted(room);
            foreach (var item in staged) item.Preview?.Dispose();
            await ReloadMessagesAsync(room, revision, popToastIfFolded: false);
        }
        catch (Exception ex)
        {
            SetReplyBusy(wasAlreadyBusy);
            if (string.IsNullOrEmpty(_composerBox.Text)) SetComposerTextProgrammatically(raw);
            _attachments.AddRange(staged);
            RebuildAttachmentsStrip();
            ShowFloatingNotice(NoticeContentFactory.StatusText(ex), 4.0);
        }
        finally
        {
            _sendingTurn = false;
        }
    }

    private async Task StopReplyAsync()
    {
        if (_stoppingTurn || _conversationId is not { } room) return;
        _stoppingTurn = true;
        try
        {
            await _api.CancelTurnAsync(room);
            SetReplyBusy(false);
            _sound.Play(DesktopPetSoundEffect.SoftClick);
            _syncBus?.PublishTurnCancelled(room);
            ShowFloatingNotice("已停止这轮回复", 2.4);
        }
        catch (Exception ex)
        {
            ShowFloatingNotice(NoticeContentFactory.StatusText(ex), 3.6);
        }
        finally
        {
            _stoppingTurn = false;
        }
    }

    private void SetReplyBusy(bool busy, bool broadcast = true)
    {
        if (_replyBusy == busy && _motion.IsThinking == busy) return;
        _replyBusy = busy;
        _motion.IsThinking = busy;
        _thinkingBubble.IsVisible = busy;
        UiMotion.SetTypingDotsActive(_thinkingDots, busy);
        UpdateStarTooltip();
        RebuildFloatingBubbles();
        UpdateFrameTimerPace();
        if (broadcast && _conversationId is { Length: > 0 } room)
            _syncBus?.PublishTurnState(room, busy ? "ModelThinking" : "Idle", busy);
    }

    private void UpdateTurnState(string? state, bool broadcast = true)
    {
        var busy = state is not null && !state.Equals("Idle", StringComparison.OrdinalIgnoreCase);
        SetReplyBusy(busy, broadcast: false);
        if (busy)
        {
            var label = state switch
            {
                "ModelThinking" => "正在思考…",
                "AgentPending" => "组织回复中…",
                "AgentSending" => "正在输入…",
                "UserPending" => "收到啦…",
                _ => "回复中…"
            };
            _thinkingLabel.Text = $"{_character?.Name ?? "普莱"}{label}";
        }
        if (broadcast && _conversationId is { Length: > 0 } room)
            _syncBus?.PublishTurnState(room, state, busy);
    }

    // ---- Keyboard Shortcuts inside the Thick Black Input Bar ----

    private async void Composer_KeyDown(object? sender, KeyEventArgs e)
    {
        if ((e.Key == Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Control)) ||
            (e.Key == Key.Insert && e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
        {
            _pasteKeyPending = true;
            return;
        }

        var shortcuts = _clientPreferences?.Shortcuts ?? new ShortcutSettings();
        if (ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.NewLine))
        {
            e.Handled = true;
            InsertComposerNewLine();
            return;
        }
        var immediate = ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.SendImmediately);
        if (ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.Send) || immediate)
        {
            e.Handled = true;
            await SendCurrentMessageAsync(immediate);
        }
    }

    private async void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (_stickerTrayOpen) SetStickerTrayOpen(false);
        else if (_replyBusy) await StopReplyAsync();
        else if (_motion.Mode == DesktopPetMode.ChatOpen) SetChatExpanded(false);
    }

    private void InsertComposerNewLine()
    {
        var text = _composerBox.Text ?? "";
        var start = Math.Clamp(Math.Min(_composerBox.SelectionStart, _composerBox.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(_composerBox.SelectionStart, _composerBox.SelectionEnd), start, text.Length);
        var nl = Environment.NewLine;
        _composerBox.Text = string.Concat(text.AsSpan(0, start), nl, text.AsSpan(end));
        _composerBox.SelectionStart = _composerBox.SelectionEnd = _composerBox.CaretIndex = start + nl.Length;
    }

    private void FocusComposer()
    {
        if (_motion.Mode != DesktopPetMode.ChatOpen || !IsVisible) return;
        if (_overlayWindow.IsVisible)
        {
            _overlayWindow.Activate();
            EnsureOverlayZOrderAndOwner();
        }
        else
        {
            Activate();
        }
        _composerBox.Focus();
        _composerBox.CaretIndex = _composerBox.Text?.Length ?? 0;
    }

    // ---- IMessengerStreamSurface Implementation ----

    Task IMessengerStreamSurface.RefreshHistoryAsync(string roomId, long revision) =>
        Dispatcher.UIThread.InvokeAsync(() => ReloadMessagesAsync(roomId, revision, popToastIfFolded: true));

    async Task IMessengerStreamSurface.RefreshRoomsAsync()
    {
        try
        {
            var unread = await _api.GetUnreadSummaryAsync();
            Dispatcher.UIThread.Post(() => _motion.UnreadCount = unread.TotalUnreadCount);
        }
        catch { }
    }

    void IMessengerStreamSurface.SetSending(bool sending) =>
        Dispatcher.UIThread.Post(() => SetReplyBusy(sending));

    void IMessengerStreamSurface.SetStatusText(string text) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_motion.Mode == DesktopPetMode.ChatOpen && !string.IsNullOrWhiteSpace(text))
                ShowFloatingNotice(text, 2.5);
        });

    void IMessengerStreamSurface.ShowTurnState(string? state) =>
        Dispatcher.UIThread.Post(() => UpdateTurnState(state));

    void IMessengerStreamSurface.ShowTurnOutcome(string text) =>
        Dispatcher.UIThread.Post(() =>
        {
            _turnStatus.Outcome(text);
            SetReplyBusy(false);
            if (!string.IsNullOrWhiteSpace(text)) ShowFloatingNotice(text, 3.0);
        });

    void IMessengerStreamSurface.ShowTurnError(PryUserError error, string roomId, long revision, bool fallback) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_conversationId != roomId || _roomRevision != revision) return;
            _turnStatus.Error(error, fallback);
            SetReplyBusy(false);
            ShowFloatingNotice(error.Headline, 4.0);
        });

    void IMessengerStreamSurface.ShowStreamError(PryUserError error, string roomId, long revision) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_conversationId != roomId || _roomRevision != revision) return;
            ShowFloatingNotice(error.Headline, 4.0);
        });

    // ---- Minimalist Flat Bold-Line Control & Style Helpers ----

    private static void ApplyLocalFlatStyles(Window target)
    {
        var inputBorder = new Style(x => x.OfType<TextBox>().Class("pet-bar-input").Template().OfType<Border>().Name("PART_BorderElement"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, Brushes.Transparent),
                new Setter(Border.BorderBrushProperty, Brushes.Transparent),
                new Setter(Border.BorderThicknessProperty, new Thickness(0))
            }
        };
        var inputHover = new Style(x => x.OfType<TextBox>().Class("pet-bar-input").Class(":pointerover").Template().OfType<Border>().Name("PART_BorderElement"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, Brushes.Transparent),
                new Setter(Border.BorderBrushProperty, Brushes.Transparent),
                new Setter(Border.BorderThicknessProperty, new Thickness(0))
            }
        };
        var inputFocus = new Style(x => x.OfType<TextBox>().Class("pet-bar-input").Class(":focus").Template().OfType<Border>().Name("PART_BorderElement"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, Brushes.Transparent),
                new Setter(Border.BorderBrushProperty, Brushes.Transparent),
                new Setter(Border.BorderThicknessProperty, new Thickness(0))
            }
        };
        var inputFocusFg = new Style(x => x.OfType<TextBox>().Class("pet-bar-input").Class(":focus"))
        {
            Setters = { new Setter(TemplatedControl.ForegroundProperty, TextLight) }
        };
        var inputWatermark = new Style(x => x.OfType<TextBox>().Class("pet-bar-input").Template().OfType<TextBlock>().Name("PART_Watermark"))
        {
            Setters =
            {
                new Setter(TextBlock.ForegroundProperty, TextMuted),
                new Setter(Visual.OpacityProperty, 0.80)
            }
        };
        var barBtnHover = new Style(x => x.OfType<Button>().Class("pet-bar-btn").Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, BarSurfaceHover) }
        };
        var barBtnActive = new Style(x => x.OfType<Button>().Class("pet-bar-btn").Class("active").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, BarSurfaceHover) }
        };
        var orbitalHover = new Style(x => x.OfType<Button>().Class("pet-orbital").Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, BarSurfaceHover) }
        };
        var tabBase = new Style(x => x.OfType<Button>().Class("pet-sticker-tab"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, BarSurfaceHover),
                new Setter(TemplatedControl.ForegroundProperty, TextLight)
            }
        };
        var tabActive = new Style(x => x.OfType<Button>().Class("pet-sticker-tab").Class("active"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, StarYellowFlat),
                new Setter(TemplatedControl.ForegroundProperty, BubbleInkText)
            }
        };
        var tabActiveHover = new Style(x => x.OfType<Button>().Class("pet-sticker-tab").Class("active").Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, StarYellowFlat) }
        };

        target.Styles.Add(inputBorder);
        target.Styles.Add(inputHover);
        target.Styles.Add(inputFocus);
        target.Styles.Add(inputFocusFg);
        target.Styles.Add(inputWatermark);
        target.Styles.Add(barBtnHover);
        target.Styles.Add(barBtnActive);
        target.Styles.Add(orbitalHover);
        target.Styles.Add(tabBase);
        target.Styles.Add(tabActive);
        target.Styles.Add(tabActiveHover);
    }

    private Button CreateStickerTab(string label, StickerFilterMode mode)
    {
        var btn = new Button
        {
            Classes = { "pet-sticker-tab" },
            Content = label,
            Height = 24, MinHeight = 24,
            Padding = new Thickness(10, 0),
            CornerRadius = new CornerRadius(12),
            FontSize = 11.5, FontWeight = FontWeight.SemiBold,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        btn.Click += (_, _) => { _stickerFilter = mode; RenderStickerGrid(); };
        return btn;
    }

    private static Button CreateBarIconButton(string iconData, string tip, Action onClick)
    {
        var btn = new Button
        {
            Classes = { "pet-bar-btn" },
            Width = 30, Height = 30, MinHeight = 30, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(15),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = PryIcons.Create(iconData, 16, TextLight)
        };
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateOrbitalButton(string iconData, string tip, Action onClick)
    {
        var btn = new Button
        {
            Classes = { "pet-orbital" },
            Width = 32, Height = 32, MinHeight = 32, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(16),
            Background = BarBlackFlat,
            BorderBrush = OutlinePlum,
            BorderThickness = new Thickness(2.8),
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = PryIcons.Create(iconData, 14, StarYellowFlat)
        };
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static string ResolveMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".txt" or ".md" => "text/plain",
        ".csv" => "text/csv",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => "application/octet-stream"
    };

    private enum StickerFilterMode { All, BuiltIn, User }
    private sealed record StagedPetAttachment(MediaAssetResponse Asset, DecodedImageAsset? Preview);
}
