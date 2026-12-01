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
using NAudio.Wave;
using Pry.App.DesktopPet;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Expression;
using Pry.Core.Models;
using Pry.App.Services;

namespace Pry.App;

public sealed partial class PryMessengerWindow : Window, IPryMainWindow, IMessengerStreamSurface
{
    private const int DefaultVisibleMessageWindow = 60;
    private readonly PryBackendClient _api;
    private readonly ConversationSyncBus? _syncBus;
    private readonly DesktopPetRegistry? _petRegistry;
    private readonly UiBitmapCache _bitmaps;
    private readonly NarrativeFollowupActions _followups;
    private readonly NarrativeFeedbackActions _feedback;
    private readonly MessengerTurnStatus _turnStatus = new();
    private readonly SidebarResizeState _sidebarResize = new(220, 400);
    private string _replyEngine = "narrator";
    private readonly List<ConversationRoom> _rooms = [];
    private readonly List<CharacterSummaryResponse> _characters = [];
    private readonly List<MediaAssetResponse> _attachments = [];
    private readonly List<StickerResponse> _stickers = [];
    private string? _lastStickerPickerTab;
    private readonly Dictionary<string, ConversationDraft> _drafts = new(StringComparer.Ordinal);
    private MediaUploadPolicyResponse? _mediaPolicy;
    private ClientPreferencesResponse? _preferences;
    private CharacterSummaryResponse? _character;
    private string? _conversationId;
    private CancellationTokenSource? _eventCancellation;
    private bool _changingRoom;
    private readonly MessengerComposerState _composer = new();
    private bool _sending => _composer.ReplyBusy;
    private bool _allowClose;
    private bool _sidebarCollapsed;
    private bool _unreadOnlyFilter;
    private bool _renamingRoom;
    private double _sidebarWidth = 278;
    private int _visibleMessageWindow = DefaultVisibleMessageWindow;
    private string _roomsRenderFingerprint = "";
    private readonly List<RenderedMessageEntry> _renderedEntries = [];
    private Control? _typingDotsControl;
    private Bitmap? _userAvatarBitmap;
    private WaveInEvent? _waveInput;
    private WaveFileWriter? _waveWriter;
    private TaskCompletionSource? _recordingStopped;
    private string? _recordingPath;
    private bool _speechBusy;
    private long _roomRevision;
    private long _roomsLoadRevision;
    public event Action<long>? UnreadChanged;

    public PryMessengerWindow() : this(PryBackendClient.Unattached(), null, null) { }

    public PryMessengerWindow(PryBackendClient api) : this(api, null, null) { }

    public PryMessengerWindow(PryBackendClient api, ConversationSyncBus? syncBus, DesktopPetRegistry? petRegistry = null)
    {
        _api = api;
        _syncBus = syncBus;
        _petRegistry = petRegistry;
        _bitmaps = new UiBitmapCache(api, 160);
        _followups = new(api);
        _feedback = new(api);
        // 后端被换掉之后命令面自己会接回来，但事件流的 Runner 早在端口空窗里按退避走到终止就返回了，
        // 此后没有任何一条路会再订阅——"重启后端后还能不能说上话"缺的就是这一句。令牌怎么换的界面不参与判断。
        _api.SessionRestored = () => Dispatcher.UIThread.Post(ReArmEventStream);
        InitializeComponent();
        _typingDotsControl = UiMotion.CreateTypingDots();
        TypingDotsHost.Content = _typingDotsControl;
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        ComposerTextBox.AddHandler(KeyDownEvent, Composer_KeyDown, RoutingStrategies.Tunnel);
        InitializeCompanionExperience();
        if (_syncBus is not null)
        {
            _syncBus.HistoryUpdated += OnBusHistoryUpdated;
            _syncBus.TurnStateChanged += OnBusTurnStateChanged;
            _syncBus.TurnSubmitted += OnBusTurnSubmitted;
            _syncBus.TurnCancelled += OnBusTurnCancelled;
            _syncBus.ConversationRead += OnBusConversationRead;
        }
        Opened += async (_, _) => await InitializeAsync();
        Closing += (_, args) =>
        {
            if (!Services.WindowClosePolicy.ShouldHideToTray(_allowClose)) return;
            args.Cancel = true;
            Hide();
        };
    }

    public string ActiveModelLink => _preferences?.ActiveModelId is { Length: > 0 } id
        ? $"当前文字模型：{id}"
        : "模型尚未配置";
    public Window HostWindow => this;
    public string AccentColor => _preferences?.Theme.AccentColor ?? "#2563EB";
    public event Func<Task>? RestartRequested;
    public event Func<Task>? StorageRestartRequested;
    public event Action<DesktopPetPreferences>? DesktopPetPreferencesChanged;
    public event Action<string, CharacterSummaryResponse?>? ActiveConversationChanged;
    public event Action? ToggleDesktopPetRequested;
    public event Action? EventStreamReArmed;

    public void SetDesktopPetActiveIndicator(bool active)
    {
        DesktopPetToggleButton.Classes.Set("active", active);
        ComposerDesktopPetButton.Classes.Set("active", active);
    }

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public async Task PrepareForExitAsync(bool stopModelService)
    {
        _allowClose = true;
        if (_syncBus is not null)
        {
            _syncBus.HistoryUpdated -= OnBusHistoryUpdated;
            _syncBus.TurnStateChanged -= OnBusTurnStateChanged;
            _syncBus.TurnSubmitted -= OnBusTurnSubmitted;
            _syncBus.TurnCancelled -= OnBusTurnCancelled;
            _syncBus.ConversationRead -= OnBusConversationRead;
        }
        UiMotion.SetTypingDotsActive(_typingDotsControl, false);
        await StopCompanionExperienceAsync();
        _eventCancellation?.Cancel();
        _waveInput?.StopRecording();
        _waveWriter?.Dispose();
        _waveInput?.Dispose();
        if (_recordingPath is not null) { try { File.Delete(_recordingPath); } catch { } }
    }

    private async Task InitializeAsync()
    {
        try
        {
            LoadingText.Text = "正在读取本地资料…";
            if (!await _api.IsHealthyAsync()) throw new InvalidOperationException("本地服务尚未就绪。");
            _preferences = await _api.GetPreferencesAsync();
            try { _mediaPolicy = await _api.GetMediaPolicyAsync(); }
            catch { _mediaPolicy = null; }
            await ApplyBackgroundAsync();
            ApplyChromeMaterial();
            await ApplyUserAvatarAsync();
            _characters.Clear();
            _characters.AddRange(await _api.GetCharactersAsync());
            _stickers.Clear();
            _stickers.AddRange(await _api.GetStickersAsync());
            _character = FindCharacter(_preferences.SelectedCharacterId) ?? _characters.FirstOrDefault();
            await ApplyCharacterAsync();
            await RefreshRoomsAsync(_preferences.ActiveConversationId);
            if (_conversationId is null) await CreateConversationAsync();
            var runtime = await _api.GetRuntimeAsync();
            UpdateConnectionIndicator(runtime);
            UpdateShortcutHint();
            UpdateHistoryLayout();
            LoadingOverlay.IsVisible = false;
            DesktopPetPreferencesChanged?.Invoke(_preferences.DesktopPet);
            StartCompanionExperience();
        }
        catch (Exception ex)
        {
            LoadingOverlay.IsVisible = false;
            HeaderConnectionText.Text = "· 连接失败";
            ConnectionDot.Fill = PryVisualTheme.Get("Error");
            ConversationStatusText.Text = NoticeContentFactory.StatusText(ex);
            ShowEmptyError("Pry 暂时无法打开对话", ex);
        }
    }

    private void UpdateConnectionIndicator(RuntimeStatusResponse runtime)
    {
        var ready = runtime.State == "ready";
        HeaderConnectionText.Text = ready ? "" : "· 模型未就绪（请到设置检查）";
        ConnectionDot.Fill = PryVisualTheme.Get(ready ? "Online" : "Warning");
    }

    private CharacterSummaryResponse? FindCharacter(string? id) =>
        _characters.FirstOrDefault(item => item.Id == id);

    private async Task ApplyUserAvatarAsync()
    {
        var name = _preferences?.UserProfile.DisplayName;
        UserAvatarFallback.Text = string.IsNullOrWhiteSpace(name) ? "你" : name.Trim()[0].ToString();
        _userAvatarBitmap = null;
        UserAvatarImage.Source = null;
        UserAvatarImage.IsVisible = false;
        UserAvatarFallback.IsVisible = true;
        if (_preferences?.UserAvatarUrl is not { Length: > 0 } url) return;
        var bitmap = await _bitmaps.GetAsync(url);
        if (bitmap is null || url != _preferences?.UserAvatarUrl) return;
        _userAvatarBitmap = bitmap;
        UserAvatarImage.Source = bitmap;
        UserAvatarImage.IsVisible = true;
        UserAvatarFallback.IsVisible = false;
    }

    private async Task ApplyBackgroundAsync()
    {
        var revision = ++_backgroundRevision;
        AppBackgroundImage.Source = null;
        AppBackgroundImage.Effect = null;
        AppBackgroundImage.IsVisible = false;
        DefaultBrandBackground.IsVisible = false;
        if (_preferences?.BackgroundUrl is not { Length: > 0 } url)
        {
            AmbientGlowLayer.IsVisible = true;
            return;
        }
        // Offline SkiaSharp pre-downscale + pre-blur once off UI thread: ZERO per-frame live BlurEffect!
        var blurRadius = _preferences.Theme.BackgroundBlurRadius;
        var bitmap = await _bitmaps.GetBlurredBackgroundAsync(url, blurRadius)
                     ?? await _bitmaps.GetAsync(url);
        if (revision != _backgroundRevision || url != _preferences?.BackgroundUrl) return;
        if (bitmap is null)
        {
            ConversationStatusText.Text = "背景暂不可用，可在外观设置重新选择";
            AmbientGlowLayer.IsVisible = true;
            return;
        }
        AppBackgroundImage.Source = bitmap;
        AppBackgroundImage.Opacity = _preferences.Theme.BackgroundImageOpacity;
        AppBackgroundImage.Effect = null;
        AppBackgroundImage.IsVisible = true;
        AmbientGlowLayer.IsVisible = false;
    }

    private void ApplyChromeMaterial()
    {
        PryVisualTheme.Apply(new ThemePreferences
        {
            ThemeMode = _preferences?.Theme.ThemeMode ?? "system",
            AccentColor = _preferences?.Theme.AccentColor ?? "#2563EB"
        });
        Background = PryVisualTheme.Get("Canvas");
        Foreground = PryVisualTheme.Get("Text");
        AmbientCanvasBackdrop.Background = PryVisualTheme.Get("Canvas");
        var glow = PryVisualTheme.Get("AmbientGlow").Color;
        AmbientGlowLayer.Background = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.12, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.10, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.65, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.55, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(glow, 0),
                new GradientStop(Color.FromArgb(0, glow.R, glow.G, glow.B), 1)
            }
        };
        AmbientGlowLayer.IsVisible = !AppBackgroundImage.IsVisible;
        NavRail.Background = PryVisualTheme.Get("Rail");
        NavRail.BorderBrush = PryVisualTheme.Get("RailBorder");
        ConversationSurface.Background = PryVisualTheme.Get("Sidebar");
        ConversationSurface.BorderBrush = PryVisualTheme.Get("Border");
        ChatHeaderSurface.Background = PryVisualTheme.Get("Header");
        ChatHeaderSurface.BorderBrush = PryVisualTheme.Get("Border");
        CompanionDrawer.Background = PryVisualTheme.Get("Panel");
        CompanionDrawer.BorderBrush = PryVisualTheme.Get("Border");
        ChatBackdropVeil.Opacity = _preferences?.Theme.BackgroundDimOpacity ?? 0;

        // Support classic/legacy 2-column companion card UI alongside modern 3-column QQ NT UI live!
        var classicCardMode = string.Equals(_preferences?.Theme.MainWindowLayoutMode, MainWindowLayoutModes.Card, StringComparison.OrdinalIgnoreCase);
        NavRail.IsVisible = !classicCardMode;
        RootShell.ColumnDefinitions[0].Width = classicCardMode ? new GridLength(0) : new GridLength(64);
        ClassicNavShortcuts.IsVisible = classicCardMode;

        var capsule = classicCardMode
                      || string.Equals(_preferences?.Theme.ChatComposerStyle, ChatComposerStyles.Capsule, StringComparison.OrdinalIgnoreCase);
        MessageListHost.MaxWidth = classicCardMode ? 860 : (capsule ? 920 : double.PositiveInfinity);
        MessageListHost.Margin = capsule ? new Thickness(24, 16, 24, 10) : new Thickness(20, 16, 20, 18);
        ComposerInnerGrid.MaxWidth = double.PositiveInfinity;
        if (capsule)
        {
            ComposerSurface.MaxWidth = classicCardMode ? 860 : 920;
            ComposerSurface.Margin = new Thickness(24, 4, 24, 16);
            ComposerSurface.CornerRadius = new CornerRadius(24);
            ComposerSurface.BorderThickness = new Thickness(1);
            ComposerSurface.Padding = new Thickness(18, 10, 16, 10);
            ComposerSurface.Background = PryVisualTheme.Get("FloatingSurface");
            ComposerSurface.BorderBrush = PryVisualTheme.Get("FloatingBorder");
            ComposerSurface.BoxShadow = default;
        }
        else
        {
            ComposerSurface.MaxWidth = double.PositiveInfinity;
            ComposerSurface.Margin = new Thickness(0);
            ComposerSurface.CornerRadius = new CornerRadius(0);
            ComposerSurface.BorderThickness = new Thickness(0, 1, 0, 0);
            ComposerSurface.Padding = new Thickness(20, 8, 20, 12);
            ComposerSurface.Background = PryVisualTheme.Get("ComposerSurface");
            ComposerSurface.BorderBrush = PryVisualTheme.Get("Border");
            ComposerSurface.BoxShadow = default;
        }
        ConversationStatusText.IsVisible = _preferences?.Theme.ShowComposerStatusHint == true;
        UpdateShortcutHint();
    }

    private void RebuildVisibleMessages()
    {
        if (_visibleMessages.Count == 0) return;
        _renderedEntries.Clear();
        MessagePanel.Children.Clear();
        ReconcileMessages(_visibleMessages, animateNew: false);
    }

    private void UpdateShortcutHint()
    {
        var shortcuts = _preferences?.Shortcuts ?? new ShortcutSettings();
        ShortcutHintText.Text = $"{shortcuts.Send} 发送 · {shortcuts.NewLine} 换行";
    }

    private async Task ApplyCharacterAsync()
    {
        var characterId = _character?.Id;
        var name = _character?.Name ?? "Pry";
        var card = _character?.CardName ?? "";
        var initial = string.IsNullOrWhiteSpace(name) ? "P" : name.Trim()[0].ToString();
        CharacterNameText.Text = name;
        CharacterAvatarFallback.Text = initial;
        HeroAvatarFallback.Text = initial;
        DrawerAvatarFallback.Text = initial;
        TypingAvatarFallback.Text = initial;
        DrawerCharacterName.Text = name;
        DrawerCharacterCard.Text = card;
        HeroCharacterTitle.Text = $"{name}，此刻在这里陪你。";
        SetAvatarVisuals(null);
        if (_character?.AvatarUrl is not { Length: > 0 } avatarUrl) return;
        var bitmap = await _bitmaps.GetAsync(avatarUrl);
        if (characterId != _character?.Id || bitmap is null) return;
        SetAvatarVisuals(bitmap);
    }

    private void SetAvatarVisuals(Bitmap? bitmap)
    {
        var has = bitmap is not null;
        CharacterAvatarImage.Source = bitmap; CharacterAvatarImage.IsVisible = has; CharacterAvatarFallback.IsVisible = !has;
        HeroAvatarImage.Source = bitmap; HeroAvatarImage.IsVisible = has; HeroAvatarFallback.IsVisible = !has;
        DrawerAvatarImage.Source = bitmap; DrawerAvatarImage.IsVisible = has; DrawerAvatarFallback.IsVisible = !has;
        TypingAvatarImage.Source = bitmap; TypingAvatarImage.IsVisible = has; TypingAvatarFallback.IsVisible = !has;
    }

    private async Task RefreshRoomsAsync(string? preferredId = null)
    {
        var loadRevision = ++_roomsLoadRevision;
        var rooms = await _api.GetConversationsAsync();
        if (loadRevision != _roomsLoadRevision) return;
        _rooms.Clear();
        _rooms.AddRange(rooms.OrderByDescending(room => room.IsPinned).ThenByDescending(room => room.UpdatedAt));
        UpdateUnreadDisplays(_rooms.Sum(room => room.UnreadCount));
        ApplyRoomFilter(force: true);
        var target = _rooms.FirstOrDefault(room => room.Id == preferredId)
                     ?? _rooms.FirstOrDefault(room => room.Id == _conversationId)
                     ?? _rooms.FirstOrDefault();
        if (target is not null) await OpenRoomAsync(target);
    }

    private void UpdateUnreadDisplays(long totalUnread)
    {
        ConversationCountText.Text = totalUnread > 0
            ? $"{_rooms.Count} 个对话 · {totalUnread} 未读"
            : (_rooms.Count == 0 ? "暂无对话" : $"{_rooms.Count} 个对话");
        RailUnreadBadge.IsVisible = totalUnread > 0;
        RailUnreadText.Text = totalUnread > 99 ? "99+" : totalUnread.ToString();
        FilterUnreadButton.Content = totalUnread > 0 ? $"未读 ({(totalUnread > 99 ? "99+" : totalUnread)})" : "未读";
        UnreadChanged?.Invoke(totalUnread);
    }

    private void ApplyRoomFilter(bool force = false)
    {
        if (_renamingRoom && !force) return;
        var query = ConversationSearchBox.Text?.Trim();
        ClearSearchButton.IsVisible = !string.IsNullOrEmpty(query);
        IEnumerable<ConversationRoom> filtered = _rooms;
        if (_unreadOnlyFilter) filtered = filtered.Where(room => room.UnreadCount > 0 || room.Id == _conversationId);
        if (!string.IsNullOrWhiteSpace(query))
            filtered = filtered.Where(room =>
                room.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                (room.LastMessagePreview?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true) ||
                (FindCharacter(room.CharacterId)?.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true));
        var visible = filtered.ToList();

        // Snapshot fingerprint avoids recreating ListBoxItems during 15s polling when nothing changed
        var fingerprint = string.Join('|', visible.Select(r =>
            $"{r.Id}:{r.Title}:{r.IsPinned}:{r.UnreadCount}:{r.UpdatedAt.Ticks}:{r.LastMessagePreview}:{r.CharacterId}"))
            + $"#{_conversationId}#{_unreadOnlyFilter}";
        if (!force && fingerprint == _roomsRenderFingerprint) return;
        _roomsRenderFingerprint = fingerprint;

        _changingRoom = true;
        ConversationList.ItemsSource = visible.Select(CreateRoomItem).ToArray();
        ConversationList.SelectedItem = ConversationList.Items.Cast<ListBoxItem>()
            .FirstOrDefault(item => item.Tag is ConversationRoom room && room.Id == _conversationId);
        _changingRoom = false;
        ConversationEmptyState.IsVisible = visible.Count == 0;
        ConversationList.IsVisible = visible.Count > 0;
    }

    private ListBoxItem CreateRoomItem(ConversationRoom room)
    {
        var roomChar = FindCharacter(room.CharacterId) ?? _character;
        var avatarHost = PryUi.AvatarCircle(roomChar?.Name ?? room.Title, 44, out var avatarImg, out var avatarFallback);
        if (roomChar?.AvatarUrl is { Length: > 0 } avatarUrl)
        {
            if (_bitmaps.TryGet(avatarUrl, out var cached) && cached is not null)
            {
                avatarImg.Source = cached;
                avatarImg.IsVisible = true;
                avatarFallback.IsVisible = false;
            }
            else _ = LoadAvatarIntoAsync(avatarImg, avatarFallback, avatarUrl);
        }

        var avatarContainer = new Grid { Width = 46, Height = 46, Children = { avatarHost } };
        if (room.IsPinned)
        {
            var pinDot = new Border
            {
                Width = 15, Height = 15, CornerRadius = new CornerRadius(8),
                Background = PryVisualTheme.Get("Accent"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Child = PryIcons.Create(PryIcons.Pin, 9, PryVisualTheme.Get("AccentText"))
            };
            avatarContainer.Children.Add(pinDot);
        }

        var title = new TextBlock
        {
            Text = room.Title,
            Foreground = PryVisualTheme.Get("Text"),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var titleEditor = new TextBox
        {
            Text = room.Title, IsVisible = false, MaxLength = 80,
            Padding = new Thickness(6, 2), MinHeight = 24, FontSize = 13
        };
        var titleArea = new Grid { Children = { title, titleEditor } };

        var timeText = new TextBlock
        {
            Text = UiMotion.FormatConversationTime(room.LastMessageAt ?? room.UpdatedAt),
            Foreground = PryVisualTheme.Get("Muted"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        topRow.Children.Add(titleArea);
        Grid.SetColumn(timeText, 1);
        topRow.Children.Add(timeText);

        var previewText = new TextBlock
        {
            Text = ConversationPreviewText.Format(room),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = PryVisualTheme.Get("Muted"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var bottomRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        bottomRow.Children.Add(previewText);
        if (room.UnreadCount > 0)
        {
            var badge = new Border
            {
                MinWidth = 18, Height = 18, CornerRadius = new CornerRadius(9),
                Padding = new Thickness(5, 0),
                Background = PryVisualTheme.Get("UnreadBadge"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = room.UnreadCount > 99 ? "99+" : room.UnreadCount.ToString(),
                    FontSize = 10.5, FontWeight = FontWeight.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(badge, 1);
            bottomRow.Children.Add(badge);
        }

        var textCol = new StackPanel
        {
            Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
            Children = { topRow, bottomRow }
        };

        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
            Margin = new Thickness(10, 9)
        };
        layout.Children.Add(avatarContainer);
        Grid.SetColumn(textCol, 1);
        layout.Children.Add(textCol);

        var item = new ListBoxItem { Tag = room, Content = layout };

        async Task CommitRenameAsync()
        {
            var value = titleEditor.Text?.Trim();
            titleEditor.IsVisible = false; title.IsVisible = true; _renamingRoom = false;
            if (string.IsNullOrWhiteSpace(value) || value == room.Title) return;
            await RunConversationMutationAsync("无法重命名会话", async () =>
            {
                await _api.UpdateConversationAsync(room.Id, new UpdateConversationRequest(value, null, null));
                await RefreshRoomsWithoutSwitchAsync();
            });
        }
        void BeginRename()
        {
            _renamingRoom = true;
            titleEditor.Text = room.Title; title.IsVisible = false; titleEditor.IsVisible = true;
            titleEditor.Focus(); titleEditor.SelectAll();
        }
        title.PointerPressed += (_, args) =>
        {
            if (ConversationList.SelectedItem != item || !args.GetCurrentPoint(title).Properties.IsLeftButtonPressed) return;
            args.Handled = true; BeginRename();
        };
        titleEditor.KeyDown += async (_, args) =>
        {
            if (args.Key == Key.Enter) { args.Handled = true; await CommitRenameAsync(); }
            else if (args.Key == Key.Escape) { args.Handled = true; titleEditor.IsVisible = false; title.IsVisible = true; _renamingRoom = false; }
        };
        titleEditor.LostFocus += async (_, _) => { if (titleEditor.IsVisible) await CommitRenameAsync(); };

        item.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (!args.GetCurrentPoint(item).Properties.IsRightButtonPressed) return;
            args.Handled = true;
            if (item.ContextMenu is null)
            {
                var rename = new MenuItem { Header = "重命名" };
                rename.Click += (_, _) => Dispatcher.UIThread.Post(BeginRename, DispatcherPriority.Input);
                var pin = new MenuItem { Header = room.IsPinned ? "取消置顶" : "置顶会话" };
                pin.Click += async (_, _) =>
                {
                    await _api.UpdateConversationAsync(room.Id, new UpdateConversationRequest(null, !room.IsPinned, null));
                    await RefreshRoomsWithoutSwitchAsync();
                };
                var confirmDelete = new MenuItem { Header = "确认永久删除" };
                confirmDelete.Click += async (_, _) => await DeleteRoomAsync(room);
                var delete = new MenuItem { Header = "删除会话", Foreground = PryVisualTheme.Get("Error"), ItemsSource = new[] { confirmDelete } };
                item.ContextMenu = new ContextMenu { ItemsSource = new[] { rename, pin, delete } };
            }
            item.ContextMenu.Open(item);
        }, RoutingStrategies.Tunnel, true);
        return item;
    }

    private async Task LoadAvatarIntoAsync(Image image, TextBlock fallback, string url)
    {
        var bitmap = await _bitmaps.GetAsync(url);
        if (bitmap is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            image.Source = bitmap;
            image.IsVisible = true;
            fallback.IsVisible = false;
        });
    }

    private async Task OpenRoomAsync(ConversationRoom room)
    {
        CancelInteractionGesture();
        SaveCurrentDraft();
        var revision = ++_roomRevision;
        _eventCancellation?.Cancel();
        _conversationId = room.Id;
        _replyEngine = "narrator";
        _turnStatus.Reset();
        TurnErrorButton.IsVisible = false;
        _composer.SetReplyBusy(false);
        _composer.StopTyping();
        UpdateTypingIndicator(false, null);
        _visibleMessages = [];
        _updatingTimeline = false;
        _visibleMessageWindow = DefaultVisibleMessageWindow;
        LoadOlderMessagesButton.IsVisible = false;
        _renderedEntries.Clear();
        MessagePanel.Children.Clear();
        NewMessagesButton.IsVisible = false;
        _ = ReportActivityAsync();
        ConversationTitleText.Text = room.Title;
        DrawerPinRoomButton.Content = room.IsPinned ? "取消置顶当前对话" : "置顶当前对话";
        if (room.CharacterId is { Length: > 0 } characterId && FindCharacter(characterId) is { } character)
        {
            _character = character;
            await ApplyCharacterAsync();
        }
        if (revision != _roomRevision) return;
        _changingRoom = true;
        ConversationList.SelectedItem = ConversationList.Items.Cast<ListBoxItem>()
            .FirstOrDefault(item => item.Tag is ConversationRoom value && value.Id == room.Id);
        _changingRoom = false;
        ConversationStatusText.Text = "正在读取消息…";
        RestoreDraft(room.Id);
        var runtimeState = await _api.GetConversationRuntimeAsync(room.Id);
        if (revision != _roomRevision) return;
        _replyEngine = runtimeState.ReplyEngine;
        DrawerFollowupsButton.IsVisible = _replyEngine == "narrator";
        var busy = runtimeState.Started && runtimeState.Phase is not (null or "Idle" or "Suspended");
        _composer.SetReplyBusy(busy);
        UpdateTypingIndicator(busy, runtimeState.Phase);
        ConversationTitleText.Text = room.Title;
        await ReloadMessagesAsync(room.Id, revision);
        if (revision != _roomRevision) return;
        if (CompanionDrawer.IsVisible) _ = RefreshCompanionDrawerActionsAsync();
        ActiveConversationChanged?.Invoke(room.Id, _character);
        StartEventStream(room.Id, revision);
    }

    private async Task ReloadMessagesAsync(string roomId, long revision, bool preservePosition = false)
    {
        var loadRevision = ++_messageLoadRevision;
        var follow = !preservePosition || IsAtMessageBottom();
        var offset = MessageScroll.Offset;
        IReadOnlyList<ChatMessage> messages;
        try { messages = await _api.GetMessagesAsync(roomId, 300); }
        catch
        {
            if (loadRevision == _messageLoadRevision) _updatingTimeline = false;
            return;
        }
        if (loadRevision != _messageLoadRevision || revision != _roomRevision || roomId != _conversationId) return;
        follow = !preservePosition || IsAtMessageBottom();
        offset = MessageScroll.Offset;
        _updatingTimeline = true;
        _visibleMessages = messages;
        ReconcileMessages(messages, animateNew: preservePosition);
        MessageEmptyState.IsVisible = messages.Count == 0;
        if (messages.Count == 0) UiMotion.AnimateScaleIn(MessageEmptyState, 0.96, 180);
        ConversationStatusText.Text = _turnStatus.History(_sending);
        _syncBus?.PublishHistory(roomId, messages);
        // Post scroll update non-blockingly at Loaded priority so SSE stream reading is NEVER starved by UI frames!
        Dispatcher.UIThread.Post(() =>
        {
            if (loadRevision != _messageLoadRevision || revision != _roomRevision) return;
            if (follow) { MessageScroll.ScrollToEnd(); NewMessagesButton.IsVisible = false; }
            else { MessageScroll.Offset = offset; NewMessagesButton.IsVisible = true; }
            _updatingTimeline = false;
            _ = MarkVisibleReadAsync();
        }, DispatcherPriority.Loaded);
    }

    private void LoadOlderMessages_Click(object? sender, RoutedEventArgs e)
    {
        if (_visibleMessages.Count == 0) return;
        _visibleMessageWindow += DefaultVisibleMessageWindow;
        var prevExtent = MessageScroll.Extent.Height;
        var prevOffset = MessageScroll.Offset.Y;
        _renderedEntries.Clear();
        MessagePanel.Children.Clear();
        ReconcileMessages(_visibleMessages, animateNew: false);
        Dispatcher.UIThread.Post(() =>
        {
            var delta = Math.Max(0, MessageScroll.Extent.Height - prevExtent);
            MessageScroll.Offset = new Vector(MessageScroll.Offset.X, prevOffset + delta);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Windowed incremental timeline reconciliation: renders at most <c>_visibleMessageWindow</c> tail messages
    /// (with 1-click "加载更早消息" expansion) and appends newly arriving messages in O(delta) without destroying existing rows.
    /// </summary>
    private void ReconcileMessages(IReadOnlyList<ChatMessage> messages, bool animateNew)
    {
        var windowSkip = Math.Max(0, messages.Count - _visibleMessageWindow);
        var slice = windowSkip == 0 ? messages : messages.Skip(windowSkip).ToArray();
        LoadOlderMessagesButton.IsVisible = windowSkip > 0;
        if (windowSkip > 0)
            LoadOlderMessagesButton.Content = $"查看更早的 {windowSkip} 条消息";

        var canAppendOnly = slice.Count >= _renderedEntries.Count && _renderedEntries.Count > 0;
        if (canAppendOnly)
        {
            for (var i = 0; i < _renderedEntries.Count; i++)
            {
                if (!SameMessage(_renderedEntries[i].Item, slice[i]))
                {
                    canAppendOnly = false;
                    break;
                }
            }
        }

        if (!canAppendOnly)
        {
            _renderedEntries.Clear();
            MessagePanel.Children.Clear();
        }

        var startIndex = canAppendOnly ? _renderedEntries.Count : 0;
        for (var i = startIndex; i < slice.Count; i++)
        {
            var current = slice[i];
            var previous = i > 0 ? slice[i - 1] : null;
            var showTimeDivider = previous is null || (current.CreatedAt - previous.CreatedAt) >= TimeSpan.FromMinutes(5);
            if (showTimeDivider)
            {
                var divider = CreateTimeDivider(current.CreatedAt);
                MessagePanel.Children.Add(divider);
            }

            var grouped = !showTimeDivider
                          && previous is not null
                          && previous.Role == current.Role
                          && current.Role != ChatRole.System
                          && (current.CreatedAt - previous.CreatedAt) < TimeSpan.FromMinutes(3);

            var row = CreateMessageRow(current, grouped);
            MessagePanel.Children.Add(row);
            _renderedEntries.Add(new RenderedMessageEntry(current, row));
            if (animateNew) UiMotion.AnimateFadeSlide(row, fromY: 10, durationMs: 180);
        }
    }

    private static bool SameMessage(ChatMessage a, ChatMessage b) =>
        a.Id == b.Id &&
        a.Role == b.Role &&
        string.Equals(a.Content, b.Content, StringComparison.Ordinal) &&
        string.Equals(a.ImagePath, b.ImagePath, StringComparison.Ordinal) &&
        string.Equals(a.StickerId, b.StickerId, StringComparison.Ordinal);

    private static Control CreateTimeDivider(DateTimeOffset timestamp) => new Border
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        Background = PryVisualTheme.Get("FloatingSurface"),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 3),
        Margin = new Thickness(0, 8, 0, 4),
        Child = new TextBlock
        {
            Text = UiMotion.FormatTimelineDivider(timestamp),
            Foreground = PryVisualTheme.Get("Muted"),
            FontSize = 11
        }
    };

    private Control CreateMessageRow(ChatMessage message, bool groupedWithPrevious)
    {
        if (message.Role == ChatRole.System)
        {
            return new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = PryVisualTheme.Get("FloatingSurface"),
                BorderBrush = PryVisualTheme.Get("Border"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 4),
                Margin = new Thickness(0, 4),
                Child = new TextBlock
                {
                    Text = message.Content,
                    Foreground = PryVisualTheme.Get("Muted"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center
                }
            };
        }

        var isUser = message.Role == ChatRole.User;
        var hasText = !string.IsNullOrWhiteSpace(message.Content);
        var isSticker = !string.IsNullOrWhiteSpace(message.StickerId);
        var mediaUrl = isSticker
            ? _stickers.FirstOrDefault(item => item.Id == message.StickerId)?.ContentUrl
            : message.ImagePath;
        var hasMedia = !string.IsNullOrWhiteSpace(mediaUrl);
        var stickerOnly = isSticker && !hasText;

        var bubbleFontSize = Math.Clamp(_preferences?.Theme.BubbleFontSize ?? 14.5, 11.5, 22);
        var maxBubbleWidth = Math.Clamp(_preferences?.Theme.BubbleMaxWidth ?? 620, 320, 780);
        var content = new StackPanel { Spacing = 8 };
        if (hasText)
        {
            content.Children.Add(new TextBlock
            {
                Text = message.Content,
                Foreground = isUser ? PryVisualTheme.Get("UserBubbleText") : PryVisualTheme.Get("Text"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = bubbleFontSize,
                LineHeight = Math.Round(bubbleFontSize * 1.55, 1)
            });
        }
        if (hasMedia)
        {
            var image = new Image
            {
                MaxWidth = isSticker ? 160 : 340,
                MaxHeight = isSticker ? 160 : 260,
                Stretch = Stretch.Uniform,
                IsVisible = false
            };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
            var imageHost = new Border
            {
                CornerRadius = new CornerRadius(isSticker ? 10 : 12),
                ClipToBounds = true,
                Cursor = isSticker ? Cursor.Default : new Cursor(StandardCursorType.Hand),
                Child = image
            };
            if (!isSticker)
            {
                var capturedMediaUrl = mediaUrl!;
                imageHost.PointerPressed += (_, args) =>
                {
                    if (!args.GetCurrentPoint(imageHost).Properties.IsLeftButtonPressed) return;
                    if (_bitmaps.TryGetMedia(capturedMediaUrl, out var cachedMedia) && cachedMedia is not null)
                        OpenLightbox(cachedMedia);
                    else if (image.Source is Bitmap bmp)
                        OpenLightbox(bmp);
                };
            }
            content.Children.Add(imageHost);
            _ = LoadMessageImageAsync(image, mediaUrl!);
        }

        var bubble = stickerOnly
            ? new Border { Background = Brushes.Transparent, Padding = new Thickness(2), Child = content }
            : new Border
            {
                MaxWidth = isUser ? Math.Min(560, maxBubbleWidth) : maxBubbleWidth,
                Padding = new Thickness(14, 10),
                CornerRadius = isUser ? new CornerRadius(16, 4, 16, 16) : new CornerRadius(4, 16, 16, 16),
                Background = isUser ? PryVisualTheme.Get("UserBubble") : PryVisualTheme.Get("AssistantBubble"),
                BorderBrush = isUser ? PryVisualTheme.Get("UserBorder") : PryVisualTheme.Get("AssistantBorder"),
                BorderThickness = new Thickness(1),
                Child = content
            };

        // Sleek hover action strip (Copy + More Menu with lazily created dedicated MenuFlyout!)
        var hoverBar = new StackPanel
        {
            Classes = { "msg-hover-bar" },
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0)
        };
        if (hasText)
        {
            var copyBtn = new Button { Classes = { "msg-mini-btn" }, Content = "复制" };
            copyBtn.Click += async (_, _) =>
            {
                if (Clipboard is not null)
                {
                    await Clipboard.SetTextAsync(message.Content);
                    ConversationStatusText.Text = "已复制消息文字";
                }
            };
            hoverBar.Children.Add(copyBtn);
        }
        var moreBtn = new Button
        {
            Classes = { "msg-mini-btn" },
            Content = "···"
        };
        moreBtn.Click += (_, _) =>
        {
            var flyout = moreBtn.Flyout ??= CreateMessageMenuFlyout(message, isUser);
            flyout.ShowAt(moreBtn);
        };
        hoverBar.Children.Add(moreBtn);

        var bubbleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left
        };
        if (isUser)
        {
            bubbleRow.Children.Add(hoverBar);
            bubbleRow.Children.Add(bubble);
        }
        else
        {
            bubbleRow.Children.Add(bubble);
            bubbleRow.Children.Add(hoverBar);
        }

        var bubbleStack = new StackPanel
        {
            Spacing = 3,
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left
        };
        if (!groupedWithPrevious)
        {
            bubbleStack.Children.Add(new TextBlock
            {
                Text = isUser
                    ? $"{(_preferences?.UserProfile.DisplayName is { Length: > 0 } u ? u : "你")}  {message.CreatedAt.LocalDateTime:HH:mm}"
                    : $"{_character?.Name ?? "Pry"}  {message.CreatedAt.LocalDateTime:HH:mm}",
                Foreground = PryVisualTheme.Get("Muted"),
                FontSize = 11,
                Margin = new Thickness(2, 0),
                HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left
            });
        }
        bubbleStack.Children.Add(bubbleRow);
        // Lazy right-click ContextMenu creation avoids pre-building hundreds of MenuItem trees on room load!
        bubbleStack.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (!args.GetCurrentPoint(bubbleStack).Properties.IsRightButtonPressed) return;
            bubbleStack.ContextMenu ??= CreateMessageContextMenu(message, isUser);
        }, RoutingStrategies.Tunnel, true);

        var avatarSize = Math.Clamp(_preferences?.Theme.AvatarSize ?? 42d, 32d, 64d);
        Control avatarSlot;
        if (groupedWithPrevious)
        {
            avatarSlot = new Border { Width = avatarSize, Height = 1 };
        }
        else if (isUser)
        {
            var userInitial = _preferences?.UserProfile.DisplayName is { Length: > 0 } uname ? uname.Trim()[0].ToString() : "你";
            Control userAvatarChild;
            if (_userAvatarBitmap is not null)
            {
                var img = new Image { Source = _userAvatarBitmap, Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.MediumQuality);
                userAvatarChild = img;
            }
            else
            {
                userAvatarChild = new TextBlock
                {
                    Text = userInitial, FontSize = Math.Max(13, avatarSize * 0.36), FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
            }
            avatarSlot = new Border
            {
                Width = avatarSize, Height = avatarSize, CornerRadius = new CornerRadius(avatarSize / 2),
                Background = PryVisualTheme.Get("Selection"),
                BorderBrush = PryVisualTheme.Get("Border"),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 14, 0, 0),
                Child = userAvatarChild
            };
        }
        else
        {
            Control charAvatarChild;
            if (CharacterAvatarImage.Source is { } source)
            {
                var img = new Image { Source = source, Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.MediumQuality);
                charAvatarChild = img;
            }
            else
            {
                charAvatarChild = new TextBlock
                {
                    Text = (_character?.Name ?? "P").FirstOrDefault().ToString(),
                    FontSize = Math.Max(13, avatarSize * 0.36), FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
            }
            var charAvatar = new Border
            {
                Width = avatarSize, Height = avatarSize, CornerRadius = new CornerRadius(avatarSize / 2),
                Background = PryVisualTheme.Get("Selection"),
                BorderBrush = PryVisualTheme.Get("FloatingBorder"),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 14, 0, 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = charAvatarChild
            };
            ToolTip.SetTip(charAvatar, "单击打开互动菜单 · 双击戳一戳");
            charAvatar.PointerPressed += async (_, args) =>
            {
                if (!args.GetCurrentPoint(charAvatar).Properties.IsLeftButtonPressed) return;
                args.Handled = true;
                await HandleMessageBubbleAvatarInteractionAsync(charAvatar, isDoubleTap: args.ClickCount >= 2);
            };
            avatarSlot = charAvatar;
        }

        var rowGrid = new Grid
        {
            ColumnDefinitions = isUser ? new ColumnDefinitions("*,Auto") : new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10
        };
        if (isUser)
        {
            rowGrid.Children.Add(bubbleStack);
            Grid.SetColumn(avatarSlot, 1);
            rowGrid.Children.Add(avatarSlot);
        }
        else
        {
            rowGrid.Children.Add(avatarSlot);
            Grid.SetColumn(bubbleStack, 1);
            rowGrid.Children.Add(bubbleStack);
        }

        return new Border
        {
            Classes = { "msg-row" },
            Background = Brushes.Transparent,
            Margin = new Thickness(0, groupedWithPrevious ? -4 : 2, 0, 0),
            Child = rowGrid
        };
    }

    private async Task LoadMessageImageAsync(Image image, string relativeUrl)
    {
        if (_bitmaps.TryGetMedia(relativeUrl, out var cached) && cached is not null)
        {
            AnimatedImagePlayer.Bind(image, cached);
            image.IsVisible = true;
            return;
        }
        var media = await _bitmaps.GetMediaAsync(relativeUrl);
        if (media is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            AnimatedImagePlayer.Bind(image, media);
            image.IsVisible = true;
        });
    }

    private ContextMenu CreateMessageContextMenu(ChatMessage message, bool isUser) =>
        new() { ItemsSource = BuildMessageMenuItems(message, isUser) };

    private MenuFlyout CreateMessageMenuFlyout(ChatMessage message, bool isUser) =>
        new()
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            ItemsSource = BuildMessageMenuItems(message, isUser)
        };

    private List<MenuItem> BuildMessageMenuItems(ChatMessage message, bool isUser)
    {
        var copy = new MenuItem { Header = "复制消息" };
        copy.Click += async (_, _) =>
        {
            if (Clipboard is not null && !string.IsNullOrWhiteSpace(message.Content))
            {
                await Clipboard.SetTextAsync(message.Content);
                ConversationStatusText.Text = "已复制消息文字";
            }
        };
        var primary = new MenuItem { Header = isUser ? "从这里重新编辑" : "重新生成这条回复" };
        var remove = new MenuItem { Header = "删除消息", Foreground = PryVisualTheme.Get("Error") };
        primary.Click += async (_, _) =>
        {
            if (_conversationId is null || _sending) return;
            try
            {
                if (isUser)
                {
                    await _api.DeleteMessageAsync(_conversationId, message.Id);
                    SetComposerText(message.Content);
                    ComposerTextBox.CaretIndex = message.Content.Length;
                    ComposerTextBox.Focus();
                    ConversationStatusText.Text = "已回到这条消息 · Ctrl+Z 可撤销";
                }
                else
                {
                    SetSending(true);
                    await _api.RegenerateAsync(_conversationId, message.Id);
                    ConversationStatusText.Text = "Pry 正在重新回复…";
                }
                await ReloadMessagesAsync(_conversationId, _roomRevision);
                await RefreshRoomsWithoutSwitchAsync();
            }
            catch (Exception ex)
            {
                SetSending(false);
                await ShowNoticeAsync(isUser ? "无法编辑这条消息" : "无法重新生成回复", ex);
            }
        };
        remove.Click += async (_, _) =>
        {
            if (_conversationId is null || _sending) return;
            try
            {
                var result = await _api.DeleteMessageAsync(_conversationId, message.Id);
                await ReloadMessagesAsync(_conversationId, _roomRevision);
                await RefreshRoomsWithoutSwitchAsync();
                ConversationStatusText.Text = result.CanUndo ? "消息已删除 · Ctrl+Z 可撤销" : "消息已删除";
            }
            catch (Exception ex) { await ShowNoticeAsync("无法删除消息", ex); }
        };
        // Legacy keeps its receipt/source boundary. Narrator reads authoritative
        // eligibility on demand, including truly delivered proactive messages.
        var scripted = !isUser && message.Source is "interaction_preset" or "proactive";
        var items = new List<MenuItem>();
        if (!string.IsNullOrWhiteSpace(message.Content)) items.Add(copy);
        if (isUser && _replyEngine == "narrator")
        {
            var later = new MenuItem { Header = "稍后续聊（到期评估，不保证发送）" };
            foreach (var minutes in new[] { 1, 10 })
            {
                var schedule = new MenuItem { Header = $"{minutes} 分钟后评估" };
                schedule.Click += async (_, _) =>
                {
                    if (_conversationId != message.ConversationId || _character?.Id is not { } character) return;
                    var room = message.ConversationId;
                    var revision = _roomRevision;
                    schedule.IsEnabled = false;
                    try
                    {
                        var result = await _followups.ScheduleAsync(_replyEngine, room, character, message.Id, minutes);
                        if (revision != _roomRevision) return;
                        if (result.Intent is { } intent)
                            ConversationStatusText.Text = NarrativeFollowupText.Confirmation(intent);
                        else await ShowNoticeAsync("还不能登记稍后续聊", NarrativeFollowupText.Blocked(result.Disposition));
                    }
                    catch (Exception ex)
                    {
                        if (revision != _roomRevision) return;
                        await ShowNoticeAsync("续聊登记未确认，请先查看本房间计划", ex);
                    }
                    finally { schedule.IsEnabled = true; }
                };
                later.Items.Add(schedule);
            }
            items.Add(later);
            var plans = new MenuItem { Header = "查看／取消本房间续聊计划" };
            plans.Click += (_, _) =>
            {
                if (_conversationId != message.ConversationId || _replyEngine != "narrator" || _character?.Id is not { } character) return;
                var panel = new NarrativeFollowupPanel(_api, message.ConversationId);
                panel.OpenContactSettings += () => ShowWorkspacePage("主动话题", new ProactiveSettingsPanel(_api, character, message.ConversationId, narrator: true));
                ShowWorkspacePage("稍后续聊计划", panel);
                _ = ReportActivityAsync();
            };
            items.Add(plans);
        }
        if (!scripted) items.Add(primary);
        if (!isUser && _replyEngine == "narrator")
        {
            var feedback = new MenuItem { Header = "表达反馈／查看与撤回" };
            feedback.Click += (_, _) =>
            {
                if (_conversationId != message.ConversationId || _replyEngine != "narrator") return;
                ShowWorkspacePage("表达反馈", new NarrativeFeedbackPanel(_feedback, message.ConversationId, message.Id,
                    _preferences?.ExplicitExpressionFeedback == true));
            };
            items.Add(feedback);
        }
        else if (!isUser && !scripted && _preferences?.ExplicitExpressionFeedback == true)
        {
            items.Add(ExplicitFeedbackItem(message, "就是这样", true));
            items.Add(ExplicitFeedbackItem(message, "别这样说", false));
        }
        items.Add(remove);
        return items;
    }

    /// <summary>
    /// 作者 2026-10-15 定的形状：态度只能来自这一次显式点击，界面不猜、后端也不猜。
    /// 失败只交给呈现层组织措辞，异常原文不进状态栏。
    /// </summary>
    private MenuItem ExplicitFeedbackItem(ChatMessage message, string label, bool approved)
    {
        var item = new MenuItem { Header = label };
        item.Click += async (_, _) =>
        {
            if (_conversationId is null) return;
            try
            {
                var result = await _api.SendExpressionFeedbackAsync(_conversationId, message.Id, approved);
                ConversationStatusText.Text = result.Outcome switch
                {
                    ExpressionFeedbackOutcomes.NothingToLearn => "这句里没有可记下的说话方式",
                    _ when approved => "已记下：这个说法保留",
                    _ => "已记下：这个说法以后不用"
                };
            }
            catch (Exception ex) { await ShowNoticeAsync("这条反应没有收下", ex); }
        };
        return item;
    }

    private void StartEventStream(string roomId, long revision)
    {
        _eventCancellation?.Cancel();
        _eventCancellation?.Dispose();
        _eventCancellation = new CancellationTokenSource();
        _ = ObserveEventsAsync(roomId, revision, _eventCancellation.Token);
    }

    /// <summary>
    /// 会话换了入口之后重新订阅。通知来自工作线程，房间与修订号在 UI 线程上读才是事实；
    /// 空房间（还没开过对话）没有可接的对象，切了房间就接当前那一间——旧的 Runner 已经被 Cancel 掉。
    /// </summary>
    private void ReArmEventStream()
    {
        EventStreamReArmed?.Invoke();
        if (_conversationId is not { Length: > 0 } room) return;
        StartEventStream(room, _roomRevision);
    }

    private async Task ObserveEventsAsync(string roomId, long revision, CancellationToken token)
    {
        var runner = new ConversationEventStreamRunner(
            (after, cancellation) => _api.ReadEventsAsync(roomId, after, cancellation));
        new MessengerEventStreamController(roomId, revision, () => _roomRevision, this).Attach(runner);
        await Task.Run(() => runner.RunAsync(token), token);
    }

    private void OnBusHistoryUpdated(string roomId, IReadOnlyList<ChatMessage> messages)
    {
        if (!string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
        var lastIncomingId = messages.LastOrDefault()?.Id ?? 0;
        var lastCurrentId = _visibleMessages.LastOrDefault()?.Id ?? 0;
        if (lastIncomingId <= lastCurrentId && messages.Count <= _visibleMessages.Count) return;
        var revision = _roomRevision;
        Dispatcher.UIThread.Post(() => _ = ReloadMessagesAsync(roomId, revision, preservePosition: true));
    }

    private void OnBusTurnStateChanged(string roomId, string? state, bool isBusy)
    {
        if (!string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
            _composer.SetReplyBusy(isBusy);
            UpdateTypingIndicator(isBusy, state);
        });
    }

    private void OnBusTurnSubmitted(string roomId)
    {
        if (!string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
        var revision = _roomRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (!string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
            _composer.SetReplyBusy(true);
            UpdateTypingIndicator(true, "UserPending");
            _ = ReloadMessagesAsync(roomId, revision, preservePosition: true);
        });
    }

    private void OnBusTurnCancelled(string roomId)
    {
        if (!string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!string.Equals(roomId, _conversationId, StringComparison.Ordinal)) return;
            _composer.SetReplyBusy(false);
            UpdateTypingIndicator(false, null);
        });
    }

    private void OnBusConversationRead(string roomId)
    {
        Dispatcher.UIThread.Post(() => _ = RefreshRoomsWithoutSwitchAsync());
    }

    async Task IMessengerStreamSurface.RefreshHistoryAsync(string roomId, long revision)
    {
        try { await Dispatcher.UIThread.InvokeAsync(() => ReloadMessagesAsync(roomId, revision, true)); }
        catch { }
    }

    async Task IMessengerStreamSurface.RefreshRoomsAsync()
    {
        try { await Dispatcher.UIThread.InvokeAsync(async () => await RefreshRoomsWithoutSwitchAsync()); }
        catch { }
    }

    void IMessengerStreamSurface.SetSending(bool sending) => Dispatcher.UIThread.Post(() => SetSending(sending));

    void IMessengerStreamSurface.SetStatusText(string text)
        => Dispatcher.UIThread.Post(() => ConversationStatusText.Text = text);

    void IMessengerStreamSurface.ShowTurnState(string? state) => Dispatcher.UIThread.Post(() => UpdateTurnState(state));

    void IMessengerStreamSurface.ShowTurnOutcome(string text) => Dispatcher.UIThread.Post(() =>
    {
        _turnStatus.Outcome(text);
        ConversationStatusText.Text = text;
        UpdateTypingIndicator(false, null);
    });

    void IMessengerStreamSurface.ShowTurnError(PryUserError error, string roomId, long revision, bool fallback)
        => Dispatcher.UIThread.Post(() => RecordStreamError(error, roomId, revision, fallback));

    void IMessengerStreamSurface.ShowStreamError(PryUserError error, string roomId, long revision)
        => Dispatcher.UIThread.Post(() => RecordStreamError(error, roomId, revision));

    private void RecordStreamError(PryUserError error, string roomId, long revision, bool fallback = false)
    {
        if (_conversationId != roomId || _roomRevision != revision) return;
        _turnStatus.Error(error, fallback);
        ConversationStatusText.Text = _turnStatus.History(_sending);
        TurnErrorButton.IsVisible = _turnStatus.LastError is not null;
        UpdateTypingIndicator(false, null);
    }

    private async void TurnError_Click(object? sender, RoutedEventArgs e)
    {
        if (_turnStatus.LastError is { } error) await ShowNoticeAsync(error.Headline, error);
    }

    private void UpdateTurnState(string? state)
    {
        var busy = state is not null && !state.Equals("Idle", StringComparison.OrdinalIgnoreCase);
        SetSending(busy);
        var phaseText = _turnStatus.Phase(state);
        ConversationStatusText.Text = phaseText;
        TurnErrorButton.IsVisible = _turnStatus.LastError is not null;
        UpdateTypingIndicator(busy, state);
        if (_conversationId is { Length: > 0 } room)
            _syncBus?.PublishTurnState(room, state, busy);
    }

    private void UpdateTypingIndicator(bool visible, string? state)
    {
        var wasVisible = TypingIndicatorRow.IsVisible;
        TypingIndicatorRow.IsVisible = visible;
        UiMotion.SetTypingDotsActive(_typingDotsControl, visible);
        if (visible)
        {
            TypingPhaseText.Text = state switch
            {
                "ModelThinking" => "正在思考…",
                "AgentPending" => "正在组织回复…",
                "AgentSending" => "正在输入…",
                "UserPending" => "正在接收你的消息…",
                _ => "正在回复…"
            };
            if (!wasVisible)
            {
                UiMotion.AnimateFadeSlide(TypingIndicatorRow, fromY: 8, durationMs: 180);
                if (IsAtMessageBottom()) Dispatcher.UIThread.Post(() => MessageScroll.ScrollToEnd(), DispatcherPriority.Loaded);
            }
        }
    }

    private void SetSending(bool value)
    {
        var changed = _composer.ReplyBusy != value;
        _composer.SetReplyBusy(value);
        if (!value) UpdateTypingIndicator(false, null);
        if (changed && _conversationId is { Length: > 0 } room)
            _syncBus?.PublishTurnState(room, value ? "ModelThinking" : "Idle", value);
    }

    private void UpdateComposerAvailability()
    {
        SendButton.IsEnabled = _composer.CanSubmit;
        CancelReplyButton.IsVisible = _composer.ReplyBusy || _composer.IsStopping;
        CancelReplyButton.IsEnabled = !_composer.IsStopping;
    }

    private async Task SendAsync(string? stickerId = null, bool immediate = false)
    {
        if (_conversationId is null || !_composer.CanSubmit) return;
        var stickerOnly = stickerId is not null;
        var draftText = stickerOnly ? "" : ComposerTextBox.Text ?? "";
        var text = draftText.Trim();
        var attachments = stickerOnly ? Array.Empty<MediaAssetResponse>() : _attachments.ToArray();
        if (text.Length == 0 && stickerId is null && attachments.Length == 0) return;
        var room = _conversationId;
        var revision = _roomRevision;
        var accepted = false;
        long clearedRevision = 0;
        if (!stickerOnly)
        {
            _drafts.Remove(room);
            SetComposerText("");
            _attachments.Clear();
            UpdateAttachmentButton();
            clearedRevision = _composer.DraftRevision;
        }
        try
        {
            accepted = await _composer.SubmitAsync(room,
                () => ReportActivityAsync(waitForPrevious: false),
                () => _api.SubmitTurnAsync(room, new SubmitTurnRequest(text, stickerId, immediate,
                    AttachmentIds: attachments.Select(item => item.Id).ToArray())));
            if (!accepted)
            {
                if (!stickerOnly && revision == _roomRevision && _composer.IsCurrentDraft(clearedRevision))
                {
                    SetComposerText(draftText);
                    _attachments.AddRange(attachments);
                    UpdateAttachmentButton();
                }
                return;
            }
            await RefreshRoomsWithoutSwitchAsync();
            if (revision == _roomRevision) await ReloadMessagesAsync(room, revision, preservePosition: true);
        }
        catch (Exception ex)
        {
            if (!accepted && revision == _roomRevision)
            {
                SetSending(false);
                if (!stickerOnly && _composer.IsCurrentDraft(clearedRevision))
                {
                    SetComposerText(draftText);
                    _attachments.AddRange(attachments);
                    UpdateAttachmentButton();
                }
            }
            await ShowNoticeAsync(accepted ? "消息已送达，界面同步失败" : "未能确认消息送达", ex);
        }
    }

    private async Task RefreshRoomsWithoutSwitchAsync()
    {
        var revision = ++_roomsLoadRevision;
        var rooms = await _api.GetConversationsAsync();
        var unread = await _api.GetUnreadSummaryAsync();
        if (revision != _roomsLoadRevision) return;
        _rooms.Clear();
        _rooms.AddRange(rooms.OrderByDescending(room => room.IsPinned).ThenByDescending(room => room.UpdatedAt));
        UpdateUnreadDisplays(unread.TotalUnreadCount);
        if (_rooms.FirstOrDefault(room => room.Id == _conversationId) is { } current)
        {
            ConversationTitleText.Text = current.Title;
            DrawerPinRoomButton.Content = current.IsPinned ? "取消置顶当前对话" : "置顶当前对话";
            var latestLocalId = _visibleMessages.LastOrDefault()?.Id ?? 0;
            var latestServerId = current.LastMessageId ?? 0;
            if (latestServerId > latestLocalId || (latestServerId == 0 && _visibleMessages.Count > 0))
                _ = ReloadMessagesAsync(current.Id, _roomRevision, preservePosition: true);
        }
        ApplyRoomFilter();
    }

    private async Task CreateConversationAsync(CharacterSummaryResponse? character = null)
    {
        try
        {
            var room = await _api.CreateConversationAsync(character?.Id ?? _character?.Id);
            await RefreshRoomsAsync(room.Id);
        }
        catch (Exception ex) { await ShowNoticeAsync("无法创建对话", ex); }
    }

    private async void ConversationList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_changingRoom || ConversationList.SelectedItem is not ListBoxItem { Tag: ConversationRoom room } || room.Id == _conversationId) return;
        try
        {
            await OpenRoomAsync(room);
            if (Bounds.Width < 900 && !_sidebarCollapsed) SetSidebarOpen(false);
        }
        catch (Exception ex) { await ShowNoticeAsync("无法打开对话", ex); }
    }

    private void ConversationSearch_TextChanged(object? sender, TextChangedEventArgs e) => ApplyRoomFilter();
    private void ClearSearch_Click(object? sender, RoutedEventArgs e) { ConversationSearchBox.Text = ""; ConversationSearchBox.Focus(); }
    private void FilterAll_Click(object? sender, RoutedEventArgs e) => SetRoomFilterMode(false);
    private void FilterUnread_Click(object? sender, RoutedEventArgs e) => SetRoomFilterMode(true);
    private void SetRoomFilterMode(bool unreadOnly)
    {
        _unreadOnlyFilter = unreadOnly;
        FilterAllButton.Classes.Set("active", !unreadOnly);
        FilterUnreadButton.Classes.Set("active", unreadOnly);
        ApplyRoomFilter(force: true);
    }

    private void StarterChip_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string prompt }) return;
        SetComposerText(prompt);
        ComposerTextBox.CaretIndex = prompt.Length;
        ComposerTextBox.Focus();
    }

    private void UserProfile_Click(object? sender, RoutedEventArgs e)
    {
        var profile = _preferences?.UserProfile;
        var name = string.IsNullOrWhiteSpace(profile?.DisplayName) ? "你" : profile!.DisplayName;
        var sig = string.IsNullOrWhiteSpace(profile?.Signature) ? "还没有写个性签名" : profile!.Signature;
        var avatar = PryUi.AvatarCircle(name, 48, out var img, out var fb);
        if (_userAvatarBitmap is not null) { img.Source = _userAvatarBitmap; img.IsVisible = true; fb.IsVisible = false; }

        var flyout = new Flyout { Placement = PlacementMode.RightEdgeAlignedTop };
        var editBtn = new Button { Content = "编辑个人资料", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(10) };
        editBtn.Click += (_, _) => { flyout.Hide(); OpenSettings(PrySettingsSection.Profile); };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        header.Children.Add(avatar);
        var info = new StackPanel
        {
            Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = sig, FontSize = 12, Foreground = PryVisualTheme.Get("Muted"), TextWrapping = TextWrapping.Wrap, MaxWidth = 180 }
            }
        };
        Grid.SetColumn(info, 1);
        header.Children.Add(info);

        flyout.Content = new StackPanel
        {
            Width = 256, Margin = new Thickness(10), Spacing = 14,
            Children = { header, PryUi.Divider(), editBtn }
        };
        flyout.ShowAt(UserProfileButton);
    }

    private async void NewConversation_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) anchor = NewConversationButton;
        try
        {
            var characters = await _api.GetCharactersAsync();
            _characters.Clear(); _characters.AddRange(characters);
            if (characters.Count == 0) { await ShowNoticeAsync("还没有角色", "请先创建一张角色卡，再开始新的会话。"); return; }
            var list = new StackPanel { Spacing = 4 };
            var choiceButtons = new List<Button>();
            var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft, FlyoutPresenterClasses = { "sticker-flyout" } };
            foreach (var character in characters)
            {
                var avatarHost = PryUi.AvatarCircle(character.Name, 40, out var avatar, out var fallback);
                if (character.AvatarUrl is { Length: > 0 } avatarUrl)
                {
                    if (_bitmaps.TryGet(avatarUrl, out var cached) && cached is not null)
                    {
                        avatar.Source = cached; avatar.IsVisible = true; fallback.IsVisible = false;
                    }
                    else _ = LoadAvatarIntoAsync(avatar, fallback, avatarUrl);
                }
                var label = new StackPanel
                {
                    Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = character.Name, FontSize = 14, FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = character.CardName, Foreground = PryVisualTheme.Get("Muted"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis }
                    }
                };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 11, Children = { avatarHost, label } };
                Grid.SetColumn(label, 1);
                var button = new Button
                {
                    Width = 276, Padding = new Thickness(10, 8), Focusable = false,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    CornerRadius = new CornerRadius(10),
                    Background = character.Id == _character?.Id ? PryVisualTheme.Get("Selection") : Brushes.Transparent,
                    Content = row
                };
                button.Classes.Add("character-choice");
                button.Click += async (_, _) =>
                {
                    flyout.Hide();
                    CloseWorkspacePage();
                    _character = character;
                    await ApplyCharacterAsync();
                    await CreateConversationAsync(character);
                };
                var index = choiceButtons.Count;
                button.KeyDown += (_, args) =>
                {
                    var offset = args.Key is Key.W or Key.Up ? -1 : args.Key is Key.S or Key.Down ? 1 : 0;
                    if (offset == 0) return;
                    args.Handled = true;
                    choiceButtons[Math.Clamp(index + offset, 0, characters.Count - 1)].Focus();
                };
                choiceButtons.Add(button);
                list.Children.Add(button);
            }
            var content = new StackPanel
            {
                Margin = new Thickness(12), Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "选择角色开启新对话", FontSize = 14.5, FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 2, 0, 0) },
                    new ScrollViewer { MaxHeight = 360, Content = list }
                }
            };
            flyout.Content = new Border
            {
                Width = 304, Background = PryVisualTheme.Get("Popup"),
                BorderBrush = PryVisualTheme.Get("FloatingBorder"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 28, Color = Color.Parse("#30000000") }),
                Child = content
            };
            var initialIndex = Math.Max(0, characters.ToList().FindIndex(item => item.Id == _character?.Id));
            flyout.Opened += (_, _) =>
            {
                foreach (var choice in choiceButtons) choice.Focusable = true;
                choiceButtons[initialIndex].Focus();
            };
            flyout.ShowAt(anchor);
        }
        catch (Exception ex) { await ShowNoticeAsync("无法读取角色", ex); }
    }

    private async void Send_Click(object? sender, RoutedEventArgs e) => await SendAsync();
    private async void Composer_KeyDown(object? sender, KeyEventArgs e)
    {
        var shortcuts = _preferences?.Shortcuts ?? new ShortcutSettings();
        if (ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.NewLine))
        {
            e.Handled = true;
            InsertComposerNewLine();
            return;
        }
        var immediate = ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.SendImmediately);
        if (!ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.Send) && !immediate) return;
        e.Handled = true;
        await SendAsync(immediate: immediate);
    }

    private void InsertComposerNewLine()
    {
        var text = ComposerTextBox.Text ?? "";
        var start = Math.Clamp(Math.Min(ComposerTextBox.SelectionStart, ComposerTextBox.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(ComposerTextBox.SelectionStart, ComposerTextBox.SelectionEnd), start, text.Length);
        var newline = Environment.NewLine;
        var updated = string.Concat(text.AsSpan(0, start), newline, text.AsSpan(end));
        ComposerTextBox.Text = updated;
        ComposerTextBox.SelectionStart = ComposerTextBox.SelectionEnd = ComposerTextBox.CaretIndex = start + newline.Length;
    }

    private static bool IsShortcutRecorderSource(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.Parent as Visual)
            if (visual is Control { Tag: "ShortcutRecorder" }) return true;
        return false;
    }

    private static bool IsTextInputSource(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.Parent as Visual)
            if (visual is TextBox) return true;
        return false;
    }

    private async void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (IsShortcutRecorderSource(e.Source)) return;
        if (e.Key == Key.Escape && ImageLightbox.IsVisible)
        {
            e.Handled = true; CloseLightbox(); return;
        }
        if (e.Key == Key.Escape && NoticeOverlay.IsVisible)
        {
            e.Handled = true; CloseNotice(); return;
        }
        if (e.Key == Key.Escape && _interactionFlyout?.IsOpen == true)
        {
            e.Handled = true; _interactionFlyout.Hide(); return;
        }
        var shortcuts = _preferences?.Shortcuts ?? new ShortcutSettings();
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            CloseWorkspacePage();
            SetSidebarOpen(true);
            ConversationSearchBox.Focus();
            ConversationSearchBox.SelectAll();
            return;
        }
        if (e.Key == Key.OemComma && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true; OpenSettings_Click(SettingsNavButton, new RoutedEventArgs()); return;
        }
        if (e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            if (WorkspacePage.IsVisible) CloseWorkspacePage();
            ToggleSidebar_Click(sender, new RoutedEventArgs());
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.D1 or Key.D2 or Key.D3)
        {
            e.Handled = true;
            if (e.Key == Key.D1) ShowChats_Click(ChatsNavButton, new RoutedEventArgs());
            else if (e.Key == Key.D2) ShowCharacters_Click(CharactersNavButton, new RoutedEventArgs());
            else ShowMemories_Click(MemoriesNavButton, new RoutedEventArgs());
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Up or Key.Down)
        {
            e.Handled = true; await SelectAdjacentRoomAsync(e.Key == Key.Up ? -1 : 1); return;
        }
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Up or Key.Down && !IsTextInputSource(e.Source) && !WorkspacePage.IsVisible)
        {
            e.Handled = true; await SelectAdjacentRoomAsync(e.Key == Key.Up ? -1 : 1); return;
        }
        if (ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.NewConversation))
        {
            e.Handled = true;
            if (WorkspacePage.IsVisible) CloseWorkspacePage();
            NewConversation_Click(NewConversationButton, new RoutedEventArgs());
            return;
        }
        if (ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.OpenStickers) && !WorkspacePage.IsVisible)
        {
            e.Handled = true; Sticker_Click(StickerButton, new RoutedEventArgs()); return;
        }
        if (ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.OpenCharacterEditor))
        {
            e.Handled = true; ShowCharacters_Click(CharactersNavButton, new RoutedEventArgs()); return;
        }
        if (e.Key == Key.Escape && WorkspacePage.IsVisible)
        {
            e.Handled = true; CloseWorkspacePage(); return;
        }
        if (e.Key == Key.Escape && CompanionDrawer.IsVisible)
        {
            e.Handled = true; SetCompanionDrawerOpen(false); return;
        }
        if (e.Key == Key.Escape && Bounds.Width < 900 && !_sidebarCollapsed)
        {
            e.Handled = true; SetSidebarOpen(false); return;
        }
        if (ShortcutGestureMatcher.Matches(e.Key, e.KeyModifiers, shortcuts.CancelReply) && _sending && _conversationId is not null)
        {
            e.Handled = true;
            try { await StopReplyAsync(); }
            catch (Exception ex) { await ShowNoticeAsync("无法停止回复", ex); }
            return;
        }
        if (IsTextInputSource(e.Source) || e.Key != Key.Z || e.KeyModifiers != KeyModifiers.Control || _conversationId is null || _sending) return;
        e.Handled = true;
        try
        {
            await _api.UndoAsync(_conversationId);
            await ReloadMessagesAsync(_conversationId, _roomRevision);
            await RefreshRoomsWithoutSwitchAsync();
            ConversationStatusText.Text = "已撤销上一条消息操作";
        }
        catch (PryBackendException ex) when (ex.Code == "validation_error")
        {
            ConversationStatusText.Text = "没有可撤销的消息操作";
        }
        catch (Exception ex) { await ShowNoticeAsync("无法撤销", ex); }
    }

    private async void CancelReply_Click(object? sender, RoutedEventArgs e)
    {
        if (_conversationId is null) return;
        try { await StopReplyAsync(); }
        catch (Exception ex) { await ShowNoticeAsync("无法停止回复", ex); }
    }

    private async Task StopReplyAsync()
    {
        if (_conversationId is not { } room) return;
        var revision = _roomRevision;
        ConversationStatusText.Text = "正在停止…";
        if (await _composer.StopAsync(room, () => _api.CancelTurnAsync(room)))
            if (revision == _roomRevision)
            {
                SetSending(false);
                _turnStatus.Outcome("已停止这轮回复");
                ConversationStatusText.Text = "已停止这轮回复";
            }
    }

    private async Task DeleteRoomAsync(ConversationRoom room) => await RunConversationMutationAsync("无法删除会话", async () =>
    {
        _drafts.Remove(room.Id);
        if (_conversationId == room.Id) { _eventCancellation?.Cancel(); _conversationId = null; }
        await _api.DeleteConversationAsync(room.Id);
        await RefreshRoomsAsync();
        if (_conversationId is null) await CreateConversationAsync();
    });

    private void SaveCurrentDraft()
    {
        if (_conversationId is null) return;
        var text = ComposerTextBox.Text ?? "";
        if (string.IsNullOrEmpty(text) && _attachments.Count == 0) _drafts.Remove(_conversationId);
        else _drafts[_conversationId] = new ConversationDraft(text, _attachments.ToArray(), _composer.DraftRevision);
    }

    private void RestoreDraft(string roomId)
    {
        _composer.StopTyping();
        SetComposerText("");
        _attachments.Clear();
        if (_drafts.TryGetValue(roomId, out var draft))
        {
            SetComposerText(draft.Text);
            _attachments.AddRange(draft.Attachments);
            ComposerTextBox.CaretIndex = ComposerTextBox.Text?.Length ?? 0;
        }
        UpdateAttachmentButton();
    }

    private async Task SelectAdjacentRoomAsync(int offset)
    {
        var rooms = ConversationList.Items.Cast<ListBoxItem>().ToArray();
        if (rooms.Length == 0) return;
        var current = Array.FindIndex(rooms, item => item.Tag is ConversationRoom room && room.Id == _conversationId);
        var index = Math.Clamp(current < 0 ? 0 : current + offset, 0, rooms.Length - 1);
        if (rooms[index].Tag is ConversationRoom room && room.Id != _conversationId) await OpenRoomAsync(room);
    }

    private sealed record ConversationDraft(string Text, IReadOnlyList<MediaAssetResponse> Attachments, long Revision);
    private sealed record RenderedMessageEntry(ChatMessage Item, Control Row);

    private async Task RunConversationMutationAsync(string errorTitle, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { await ShowNoticeAsync(errorTitle, ex); }
    }

    private async void Attach_Click(object? sender, RoutedEventArgs e)
    {
        if (_mediaPolicy is null)
        {
            try { _mediaPolicy = await _api.GetMediaPolicyAsync(); }
            catch (Exception ex)
            {
                await ShowNoticeAsync("暂时无法添加附件", ex);
                return;
            }
        }
        if (_mediaPolicy is not { } policy) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "添加到消息", AllowMultiple = true });
        var remaining = Math.Max(0, policy.MaximumAttachmentsPerTurn - _attachments.Count);
        if (remaining == 0)
        {
            await ShowNoticeAsync("附件数量已达上限", $"每条消息最多添加 {policy.MaximumAttachmentsPerTurn} 个附件。");
            return;
        }
        var selected = files.Take(remaining).ToArray();
        if (files.Count > remaining)
            await ShowNoticeAsync("部分附件未添加", $"每条消息最多添加 {policy.MaximumAttachmentsPerTurn} 个附件，本次只处理前 {remaining} 个。");
        var largeFiles = selected.Select(file => file.TryGetLocalPath()).Where(path => path is not null && File.Exists(path))
            .Select(path => new FileInfo(path!)).Where(file => file.Length > policy.WarningThresholdBytes).ToArray();
        if (largeFiles.Length > 0)
        {
            var names = string.Join("、", largeFiles.Take(3).Select(file => file.Name));
            if (largeFiles.Length > 3) names += $"等 {largeFiles.Length} 个文件";
            await ShowNoticeAsync("附件较大", $"{names} 上传和处理可能需要更长时间。");
        }
        foreach (var file in selected)
        {
            var path = file.TryGetLocalPath();
            if (path is null) continue;
            try
            {
                await using var stream = File.OpenRead(path);
                _attachments.Add(await _api.UploadAsync(stream, Path.GetFileName(path), ContentType(path)));
            }
            catch (Exception ex) { await ShowNoticeAsync($"附件没有添加：{file.Name}", ex); }
        }
        UpdateAttachmentButton();
    }

    private async void VoiceButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_speechBusy) return;
        if (_waveInput is null) await StartRecordingAsync();
        else await StopRecordingAndRecognizeAsync();
    }

    private async Task StartRecordingAsync()
    {
        try
        {
            var speechId = _preferences?.ActiveSpeechModelId ?? throw new InvalidOperationException("请先在设置中选择语音识别模型。");
            var profile = (await _api.GetSpeechModelsAsync()).FirstOrDefault(item => item.Id == speechId);
            if (profile is null || !profile.Available) throw new InvalidOperationException("所选语音识别模型当前不可用。");
            if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("没有检测到可用麦克风。");
            var tempDirectory = Path.Combine(Path.GetTempPath(), "PryCompanion"); Directory.CreateDirectory(tempDirectory);
            _recordingPath = Path.Combine(tempDirectory, $"voice-{Guid.NewGuid():N}.wav");
            _recordingStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waveInput = new WaveInEvent { WaveFormat = new WaveFormat(profile.SampleRate, 16, 1), BufferMilliseconds = 80 };
            _waveWriter = new WaveFileWriter(_recordingPath, _waveInput.WaveFormat);
            _waveInput.DataAvailable += (_, args) => _waveWriter?.Write(args.Buffer, 0, args.BytesRecorded);
            _waveInput.RecordingStopped += (_, args) =>
            {
                _waveWriter?.Dispose(); _waveWriter = null;
                if (args.Exception is not null) _recordingStopped?.TrySetException(args.Exception); else _recordingStopped?.TrySetResult();
            };
            _waveInput.StartRecording();
            VoiceButton.Content = PryIcons.Create(PryIcons.StopSquare, 14, Brushes.White);
            VoiceButton.Classes.Add("recording");
            ConversationStatusText.Text = "正在录音，再次点击结束";
        }
        catch (Exception ex) { await ResetRecordingAsync(); await ShowNoticeAsync("无法开始录音", ex); }
    }

    private async Task StopRecordingAndRecognizeAsync()
    {
        _speechBusy = true; VoiceButton.IsEnabled = false; ConversationStatusText.Text = "正在识别语音…";
        try
        {
            _waveInput!.StopRecording(); if (_recordingStopped is not null) await _recordingStopped.Task;
            _waveInput.Dispose(); _waveInput = null;
            var path = _recordingPath ?? throw new InvalidOperationException("没有可转写的录音。");
            await using var recording = File.OpenRead(path);
            var uploaded = await _api.UploadAsync(recording, Path.GetFileName(path), "audio/wav");
            var text = (await _api.TranscribeAsync(uploaded.Id)).Text;
            if (string.IsNullOrWhiteSpace(text)) await ShowNoticeAsync("没有识别到文字", "请靠近麦克风后重试。");
            else
            {
                var existing = ComposerTextBox.Text ?? "";
                SetComposerText(string.IsNullOrWhiteSpace(existing) ? text : $"{existing.TrimEnd()} {text}");
                ComposerTextBox.CaretIndex = ComposerTextBox.Text?.Length ?? 0; ComposerTextBox.Focus();
            }
        }
        catch (Exception ex) { await ShowNoticeAsync("语音识别失败", ex); }
        finally { await ResetRecordingAsync(); }
    }

    private Task ResetRecordingAsync()
    {
        _waveWriter?.Dispose(); _waveWriter = null; _waveInput?.Dispose(); _waveInput = null;
        if (_recordingPath is not null) { try { File.Delete(_recordingPath); } catch { } }
        _recordingPath = null; _recordingStopped = null; _speechBusy = false;
        VoiceButton.Content = PryIcons.Create(PryIcons.Mic, 18);
        VoiceButton.Classes.Remove("recording");
        VoiceButton.IsEnabled = true;
        if (!_sending) ConversationStatusText.Text = _turnStatus.History(false);
        return Task.CompletedTask;
    }

    private void UpdateAttachmentButton()
    {
        _composer.DraftChanged(userEdit: false);
        ToolTip.SetTip(AttachButton, _attachments.Count == 0 ? "添加图片或文档附件" : $"已添加 {_attachments.Count} 个附件");
        AttachButton.Classes.Set("active", _attachments.Count > 0);
        AttachmentDraftPanel.Children.Clear();
        foreach (var attachment in _attachments.ToArray())
        {
            var remove = new Button
            {
                Content = "×", FontSize = 11, Width = 20, Height = 20, MinHeight = 20,
                Padding = new Thickness(0), CornerRadius = new CornerRadius(10),
                Background = PryVisualTheme.Get("Popup"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 3, 0)
            };
            remove.Click += (_, _) => { _attachments.Remove(attachment); UpdateAttachmentButton(); };
            var isImage = attachment.Kind.Equals("Image", StringComparison.OrdinalIgnoreCase);
            var preview = new Grid { Width = isImage ? 76 : 164, Height = 56, Margin = new Thickness(0, 0, 8, 6) };
            var background = new Border
            {
                Background = PryVisualTheme.Get("Card"),
                BorderBrush = PryVisualTheme.Get("Border"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8),
                Child = new TextBlock
                {
                    Text = attachment.Name, FontSize = 11.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Bottom
                }
            };
            preview.Children.Add(background);
            preview.Children.Add(remove);
            AttachmentDraftPanel.Children.Add(preview);
            if (attachment.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                _ = LoadAttachmentPreviewAsync(background, attachment.DownloadUrl);
        }
        AttachmentDraftPanel.IsVisible = _attachments.Count > 0;
    }

    private async Task LoadAttachmentPreviewAsync(Border host, string url)
    {
        var media = await _bitmaps.GetMediaAsync(url);
        if (media is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
            AnimatedImagePlayer.Bind(image, media);
            host.Padding = new Thickness(0);
            host.ClipToBounds = true;
            host.Child = image;
        });
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif",
        ".txt" or ".md" => "text/plain", ".csv" => "text/csv", ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => "application/octet-stream"
    };

    private static string ResolveStickerPack(StickerResponse item) =>
        StickerCatalog.NormalizePackName(item.Pack, item.Source);

    private static bool IsStickerEditableInPicker(StickerResponse item) =>
        item.Source == StickerSource.User || item.Id.StartsWith(StickerCatalog.CustomBuiltInIdPrefix, StringComparison.Ordinal);

    private async Task<int> ImportStickersIntoPackAsync(string packName)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"导入表情到「{packName}」（支持多选）",
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.ImageAll]
        });
        if (files.Count == 0) return 0;

        var localPaths = files
            .Select(f => (File: f, Path: f.TryGetLocalPath()))
            .Where(x => !string.IsNullOrWhiteSpace(x.Path) && File.Exists(x.Path))
            .ToArray();
        var gifTotal = localPaths.Count(x => StickerCatalog.IsAnimatedPath(x.Path));
        var gifIndex = 0;

        var importedCount = 0;
        foreach (var entry in localPaths)
        {
            var path = entry.Path!;
            var fileName = entry.File.Name;
            var baseName = Path.GetFileNameWithoutExtension(fileName)?.Trim();
            var name = string.IsNullOrWhiteSpace(baseName) ? "未命名表情" : baseName;
            IReadOnlyList<string> tags = [name];
            string? motionDescription = null;

            if (StickerCatalog.IsAnimatedPath(path))
            {
                gifIndex++;
                var gifBytes = await File.ReadAllBytesAsync(path);
                var dialog = new GifStickerImportDialog(_api, gifBytes, fileName, packName, gifIndex, gifTotal);
                var review = await dialog.ShowDialog<GifStickerImportResult?>(this);
                if (review is null) continue;
                name = review.Name;
                motionDescription = review.MotionDescription;
                tags = review.Emotions;
            }

            await using var stream = File.OpenRead(path);
            var media = await _api.UploadAsync(stream, fileName, ContentType(path));
            await _api.ImportStickerAsync(media.Id, name, tags, pack: packName, motionDescription: motionDescription);
            importedCount++;
        }
        return importedCount;
    }

    private async void Sticker_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) return;
        try
        {
            var stickers = (await _api.GetStickersAsync()).Where(item => item.Enabled).ToList();
            var packs = await _api.GetStickerPacksAsync();
            _stickers.Clear();
            _stickers.AddRange(stickers);

            var flyout = new Flyout { Placement = PlacementMode.TopEdgeAlignedLeft, FlyoutPresenterClasses = { "sticker-flyout" } };
            var grid = new WrapPanel { Orientation = Orientation.Horizontal };
            var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var statusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = PryVisualTheme.Get("Muted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsVisible = false
            };

            // Sleek inline prompt strip for create-tab / rename-tab / rename-sticker without closing the flyout
            var promptLabel = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var promptBox = new TextBox { MinHeight = 28, Height = 28, FontSize = 12.5, MaxLength = 40, Padding = new Thickness(8, 3) };
            var promptConfirm = new Button { Content = "确定", Classes = { "primary" }, Height = 28, MinHeight = 28, Padding = new Thickness(10, 0), CornerRadius = new CornerRadius(8), FontSize = 12 };
            var promptCancel = new Button { Content = "取消", Height = 28, MinHeight = 28, Padding = new Thickness(8, 0), CornerRadius = new CornerRadius(8), FontSize = 12 };
            var promptGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 6 };
            promptGrid.Children.Add(promptLabel);
            Grid.SetColumn(promptBox, 1); promptGrid.Children.Add(promptBox);
            Grid.SetColumn(promptConfirm, 2); promptGrid.Children.Add(promptConfirm);
            Grid.SetColumn(promptCancel, 3); promptGrid.Children.Add(promptCancel);
            var promptBar = new Border
            {
                IsVisible = false,
                Padding = new Thickness(8, 6),
                CornerRadius = new CornerRadius(10),
                Background = PryVisualTheme.Get("Card"),
                BorderBrush = PryVisualTheme.Get("Accent"),
                BorderThickness = new Thickness(1),
                Child = promptGrid
            };
            Func<string, Task>? promptAction = null;

            void ShowStatus(string text)
            {
                statusText.Text = text;
                statusText.IsVisible = !string.IsNullOrWhiteSpace(text);
            }

            void HidePrompt()
            {
                promptBar.IsVisible = false;
                promptAction = null;
            }

            void OpenInlinePrompt(string title, string initial, string watermark, Func<string, Task> onConfirm)
            {
                promptLabel.Text = title;
                promptBox.Watermark = watermark;
                promptBox.Text = initial;
                promptAction = onConfirm;
                promptBar.IsVisible = true;
                Dispatcher.UIThread.Post(() => { promptBox.Focus(); promptBox.SelectAll(); }, DispatcherPriority.Input);
            }

            async Task SubmitPromptAsync()
            {
                var action = promptAction;
                var value = promptBox.Text?.Trim() ?? "";
                if (action is null) return;
                if (string.IsNullOrWhiteSpace(value)) { ShowStatus("名称不能为空"); return; }
                promptConfirm.IsEnabled = false;
                try
                {
                    await action(value);
                    HidePrompt();
                }
                catch (Exception ex) { ShowStatus(PryErrorPresenter.Describe(ex).Headline); }
                finally { promptConfirm.IsEnabled = true; }
            }

            promptConfirm.Click += async (_, _) => await SubmitPromptAsync();
            promptCancel.Click += (_, _) => HidePrompt();
            promptBox.KeyDown += async (_, args) =>
            {
                if (args.Key == Key.Enter) { args.Handled = true; await SubmitPromptAsync(); }
                else if (args.Key == Key.Escape) { args.Handled = true; HidePrompt(); }
            };

            string activeTabKey = ResolveInitialTab();
            string ResolveInitialTab()
            {
                if (!string.IsNullOrWhiteSpace(_lastStickerPickerTab) && IsValidTabKey(_lastStickerPickerTab))
                    return _lastStickerPickerTab;
                var currentCharName = _character?.Name?.Trim();
                if (!string.IsNullOrWhiteSpace(currentCharName) &&
                    packs.BuiltInPacks.Any(p => string.Equals(p.Name, currentCharName, StringComparison.OrdinalIgnoreCase)))
                {
                    var match = packs.BuiltInPacks.First(p => string.Equals(p.Name, currentCharName, StringComparison.OrdinalIgnoreCase));
                    return "builtin:" + match.Name;
                }
                if (packs.BuiltInPacks.Count > 0) return "builtin:" + packs.BuiltInPacks[0].Name;
                return "all";
            }

            bool IsValidTabKey(string key) =>
                key == "all" ||
                (key.StartsWith("builtin:", StringComparison.Ordinal) &&
                 packs.BuiltInPacks.Any(p => string.Equals(p.Name, key[8..], StringComparison.OrdinalIgnoreCase))) ||
                (key.StartsWith("user:", StringComparison.Ordinal) &&
                 packs.UserPacks.Any(p => string.Equals(p.Name, key[5..], StringComparison.OrdinalIgnoreCase)));

            string DefaultTargetUserPack() =>
                activeTabKey.StartsWith("user:", StringComparison.Ordinal)
                    ? activeTabKey[5..]
                    : (packs.UserPacks.FirstOrDefault()?.Name ?? StickerCatalog.DefaultUserPackName);

            async Task ReloadDataAsync(string? nextTabKey = null)
            {
                var freshStickers = (await _api.GetStickersAsync()).Where(item => item.Enabled).ToList();
                packs = await _api.GetStickerPacksAsync();
                stickers.Clear();
                stickers.AddRange(freshStickers);
                _stickers.Clear();
                _stickers.AddRange(freshStickers);
                if (!string.IsNullOrWhiteSpace(nextTabKey) && IsValidTabKey(nextTabKey))
                    activeTabKey = nextTabKey;
                else if (!IsValidTabKey(activeTabKey))
                    activeTabKey = ResolveInitialTab();
                _lastStickerPickerTab = activeTabKey;
                RenderTabs();
                RenderGrid();
            }

            async Task RunImportAndReopenAsync(string targetPack)
            {
                flyout.Hide();
                try
                {
                    var count = await ImportStickersIntoPackAsync(targetPack);
                    if (count > 0)
                    {
                        _lastStickerPickerTab = "user:" + targetPack;
                        await ReloadDataAsync("user:" + targetPack);
                        ShowStatus($"已导入 {count} 个表情到「{targetPack}」");
                    }
                    flyout.ShowAt(anchor);
                }
                catch (Exception ex) { await ShowNoticeAsync("导入表情失败", ex); }
            }

            void BeginCreatePackPrompt() => OpenInlinePrompt("新建标签页", "", "输入自定义标签页名称…", async newName =>
            {
                await _api.CreateStickerPackAsync(newName);
                await ReloadDataAsync("user:" + newName);
                ShowStatus($"已新建表情标签页「{newName}」");
            });

            void BeginRenamePackPrompt(string oldName) => OpenInlinePrompt("重命名标签页", oldName, "输入新的标签页名称…", async newName =>
            {
                if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;
                await _api.RenameStickerPackAsync(oldName, newName);
                var nextKey = string.Equals(activeTabKey, "user:" + oldName, StringComparison.OrdinalIgnoreCase)
                    ? "user:" + newName
                    : activeTabKey;
                await ReloadDataAsync(nextKey);
                ShowStatus($"已将标签页重命名为「{newName}」");
            });

            async Task DeletePackQuickAsync(string packName)
            {
                try
                {
                    await _api.DeleteStickerPackAsync(packName);
                    var nextKey = string.Equals(activeTabKey, "user:" + packName, StringComparison.OrdinalIgnoreCase) ? "all" : activeTabKey;
                    await ReloadDataAsync(nextKey);
                    ShowStatus($"已删除标签页「{packName}」（原有表情已安全移至保留标签页）");
                }
                catch (Exception ex) { ShowStatus(PryErrorPresenter.Describe(ex).Headline); }
            }

            void BeginRenameStickerPrompt(StickerResponse sticker) => OpenInlinePrompt("重命名表情", sticker.Name, "输入新的表情名称…", async newName =>
            {
                if (string.Equals(sticker.Name, newName, StringComparison.Ordinal)) return;
                await _api.UpdateStickerAsync(sticker.Id, new UpdateStickerRequest(newName, sticker.Emotions, sticker.InteractionRole, sticker.LikelyBackchannel)
                {
                    Pack = ResolveStickerPack(sticker),
                    MotionDescription = sticker.MotionDescription
                });
                await ReloadDataAsync(activeTabKey);
                ShowStatus($"已将表情重命名为「{newName}」");
            });

            var emptyState = new StackPanel
            {
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16),
                IsVisible = false
            };

            void RenderGrid()
            {
                grid.Children.Clear();
                emptyState.Children.Clear();
                emptyState.IsVisible = false;

                IEnumerable<StickerResponse> visible = stickers;
                if (activeTabKey.StartsWith("builtin:", StringComparison.Ordinal))
                {
                    var packName = activeTabKey[8..];
                    visible = stickers.Where(s => s.Source == StickerSource.BuiltIn &&
                        string.Equals(ResolveStickerPack(s), packName, StringComparison.OrdinalIgnoreCase));
                }
                else if (activeTabKey.StartsWith("user:", StringComparison.Ordinal))
                {
                    var packName = activeTabKey[5..];
                    visible = stickers.Where(s => s.Source == StickerSource.User &&
                        string.Equals(ResolveStickerPack(s), packName, StringComparison.OrdinalIgnoreCase));
                }

                var listItems = visible.ToArray();
                if (listItems.Length == 0)
                {
                    var isUserTab = activeTabKey.StartsWith("user:", StringComparison.Ordinal);
                    var currentPack = DefaultTargetUserPack();
                    emptyState.Children.Add(new TextBlock
                    {
                        Text = isUserTab ? $"「{currentPack}」里还没有表情" : "当前分类还没有表情",
                        Foreground = PryVisualTheme.Get("Muted"),
                        FontSize = 12.5,
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                    var importQuick = new Button
                    {
                        Content = $"+ 导入图片到「{currentPack}」",
                        Classes = { "primary" },
                        CornerRadius = new CornerRadius(14),
                        HorizontalAlignment = HorizontalAlignment.Center
                    };
                    importQuick.Click += async (_, _) => await RunImportAndReopenAsync(currentPack);
                    emptyState.Children.Add(importQuick);
                    emptyState.IsVisible = true;
                    return;
                }

                foreach (var sticker in listItems)
                {
                    var image = new Image { Width = 68, Height = 68, Stretch = Stretch.Uniform };
                    RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
                    var button = new Button
                    {
                        Width = 82, Height = 82, Margin = new Thickness(3), Padding = new Thickness(6),
                        CornerRadius = new CornerRadius(12), Content = image, Background = Brushes.Transparent
                    };
                    var packLabel = ResolveStickerPack(sticker);
                    ToolTip.SetTip(button, $"{(string.IsNullOrWhiteSpace(sticker.Name) ? "表情" : sticker.Name)} · {packLabel}（右键可快速操作）");
                    var captured = sticker;
                    button.Click += async (_, _) => { flyout.Hide(); await SendAsync(captured.Id); };
                    button.AddHandler(PointerPressedEvent, (_, args) =>
                    {
                        if (!args.GetCurrentPoint(button).Properties.IsRightButtonPressed) return;
                        args.Handled = true;
                        var menuItems = new List<object>();

                        var sendItem = new MenuItem { Header = "发送表情" };
                        sendItem.Click += async (_, _) => { flyout.Hide(); await SendAsync(captured.Id); };
                        menuItems.Add(sendItem);

                        if (IsStickerEditableInPicker(captured))
                        {
                            var renameItem = new MenuItem { Header = "重命名表情" };
                            renameItem.Click += (_, _) => BeginRenameStickerPrompt(captured);
                            menuItems.Add(renameItem);

                            if (captured.Source == StickerSource.User && packs.UserPacks.Count > 1)
                            {
                                var currentStickerPack = ResolveStickerPack(captured);
                                var moveSubItems = packs.UserPacks
                                    .Where(p => !string.Equals(p.Name, currentStickerPack, StringComparison.OrdinalIgnoreCase))
                                    .Select(p =>
                                    {
                                        var targetPack = p.Name;
                                        var mi = new MenuItem { Header = targetPack };
                                        mi.Click += async (_, _) =>
                                        {
                                            try
                                            {
                                                await _api.UpdateStickerAsync(captured.Id,
                                                    new UpdateStickerRequest(captured.Name, captured.Emotions, captured.InteractionRole, captured.LikelyBackchannel)
                                                    {
                                                        Pack = targetPack,
                                                        MotionDescription = captured.MotionDescription
                                                    });
                                                await ReloadDataAsync(activeTabKey);
                                                ShowStatus($"已将「{captured.Name}」移动到「{targetPack}」");
                                            }
                                            catch (Exception ex) { ShowStatus(PryErrorPresenter.Describe(ex).Headline); }
                                        };
                                        return mi;
                                    }).ToArray();
                                if (moveSubItems.Length > 0)
                                    menuItems.Add(new MenuItem { Header = "移动到标签页", ItemsSource = moveSubItems });
                            }

                            var deleteItem = new MenuItem { Header = "删除表情", Foreground = PryVisualTheme.Get("Error") };
                            deleteItem.Click += async (_, _) =>
                            {
                                try
                                {
                                    await _api.DeleteStickerAsync(captured.Id);
                                    await ReloadDataAsync(activeTabKey);
                                    ShowStatus($"已删除表情「{captured.Name}」");
                                }
                                catch (Exception ex) { ShowStatus(PryErrorPresenter.Describe(ex).Headline); }
                            };
                            menuItems.Add(deleteItem);
                        }

                        menuItems.Add(new Separator());
                        if (activeTabKey.StartsWith("user:", StringComparison.Ordinal))
                        {
                            var activeUserPack = activeTabKey[5..];
                            var importHere = new MenuItem { Header = $"导入图片到「{activeUserPack}」" };
                            importHere.Click += async (_, _) => await RunImportAndReopenAsync(activeUserPack);
                            menuItems.Add(importHere);
                        }
                        var inspectItem = new MenuItem { Header = "在表情管理中查看" };
                        inspectItem.Click += (_, _) => { flyout.Hide(); OpenStickerManager(captured.Id); };
                        menuItems.Add(inspectItem);

                        var cm = new ContextMenu { ItemsSource = menuItems };
                        button.ContextMenu = cm;
                        cm.Open(button);
                    }, RoutingStrategies.Tunnel, true);

                    grid.Children.Add(button);
                    _ = LoadMessageImageAsync(image, captured.ContentUrl);
                }
            }

            void RenderTabs()
            {
                tabStrip.Children.Clear();

                Button MakeTabChip(string label, string key, string? tip = null)
                {
                    var chip = new Button { Classes = { "chip" }, Content = label };
                    chip.Classes.Set("active", string.Equals(activeTabKey, key, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrWhiteSpace(tip)) ToolTip.SetTip(chip, tip);
                    chip.Click += (_, _) =>
                    {
                        activeTabKey = key;
                        _lastStickerPickerTab = key;
                        HidePrompt();
                        RenderTabs();
                        RenderGrid();
                    };
                    return chip;
                }

                var allChip = MakeTabChip("全部", "all", "查看所有可用表情");
                allChip.AddHandler(PointerPressedEvent, (_, args) =>
                {
                    if (!args.GetCurrentPoint(allChip).Properties.IsRightButtonPressed) return;
                    args.Handled = true;
                    var addTab = new MenuItem { Header = "新建自定义标签页" };
                    addTab.Click += (_, _) => BeginCreatePackPrompt();
                    var openMgr = new MenuItem { Header = "打开表情管理" };
                    openMgr.Click += (_, _) => { flyout.Hide(); OpenStickerManager(); };
                    var cm = new ContextMenu { ItemsSource = new object[] { addTab, openMgr } };
                    allChip.ContextMenu = cm;
                    cm.Open(allChip);
                }, RoutingStrategies.Tunnel, true);
                tabStrip.Children.Add(allChip);

                foreach (var bp in packs.BuiltInPacks)
                {
                    var key = "builtin:" + bp.Name;
                    var chip = MakeTabChip(bp.Name, key, $"角色「{bp.Name}」专属内置表情（共 {bp.Count} 个，仅同名角色会自动发送）");
                    chip.AddHandler(PointerPressedEvent, (_, args) =>
                    {
                        if (!args.GetCurrentPoint(chip).Properties.IsRightButtonPressed) return;
                        args.Handled = true;
                        var addTab = new MenuItem { Header = "新建自定义标签页" };
                        addTab.Click += (_, _) => BeginCreatePackPrompt();
                        var openMgr = new MenuItem { Header = "打开表情管理" };
                        openMgr.Click += (_, _) => { flyout.Hide(); OpenStickerManager(); };
                        var cm = new ContextMenu { ItemsSource = new object[] { addTab, openMgr } };
                        chip.ContextMenu = cm;
                        cm.Open(chip);
                    }, RoutingStrategies.Tunnel, true);
                    tabStrip.Children.Add(chip);
                }

                foreach (var up in packs.UserPacks)
                {
                    var packName = up.Name;
                    var key = "user:" + packName;
                    var chip = MakeTabChip(packName, key, $"自定义表情标签页「{packName}」（共 {up.Count} 个，右键可重命名/导入/删除）");
                    chip.AddHandler(PointerPressedEvent, (_, args) =>
                    {
                        if (!args.GetCurrentPoint(chip).Properties.IsRightButtonPressed) return;
                        args.Handled = true;
                        var items = new List<object>();

                        var importItem = new MenuItem { Header = $"导入图片到「{packName}」" };
                        importItem.Click += async (_, _) => await RunImportAndReopenAsync(packName);
                        items.Add(importItem);

                        var renameItem = new MenuItem { Header = "重命名标签页" };
                        renameItem.Click += (_, _) => BeginRenamePackPrompt(packName);
                        items.Add(renameItem);

                        var createItem = new MenuItem { Header = "新建标签页" };
                        createItem.Click += (_, _) => BeginCreatePackPrompt();
                        items.Add(createItem);

                        if (packs.UserPacks.Count > 1)
                        {
                            var deleteItem = new MenuItem { Header = "删除标签页", Foreground = PryVisualTheme.Get("Error") };
                            deleteItem.Click += async (_, _) => await DeletePackQuickAsync(packName);
                            items.Add(new Separator());
                            items.Add(deleteItem);
                        }

                        var cm = new ContextMenu { ItemsSource = items };
                        chip.ContextMenu = cm;
                        cm.Open(chip);
                    }, RoutingStrategies.Tunnel, true);
                    tabStrip.Children.Add(chip);
                }
            }

            var gridContainer = new Grid { Background = Brushes.Transparent, Children = { grid, emptyState } };
            var list = new ScrollViewer
            {
                Content = gridContainer,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            // Right-clicking empty area of the sticker grid opens quick pack/import actions
            gridContainer.AddHandler(PointerPressedEvent, (_, args) =>
            {
                if (!args.GetCurrentPoint(gridContainer).Properties.IsRightButtonPressed) return;
                if (args.Handled) return;
                args.Handled = true;
                var targetPack = DefaultTargetUserPack();
                var importHere = new MenuItem { Header = $"导入图片到「{targetPack}」" };
                importHere.Click += async (_, _) => await RunImportAndReopenAsync(targetPack);
                var createTab = new MenuItem { Header = "新建自定义标签页" };
                createTab.Click += (_, _) => BeginCreatePackPrompt();
                var openMgr = new MenuItem { Header = "打开表情管理" };
                openMgr.Click += (_, _) => { flyout.Hide(); OpenStickerManager(); };
                var cm = new ContextMenu { ItemsSource = new object[] { importHere, createTab, new Separator(), openMgr } };
                gridContainer.ContextMenu = cm;
                cm.Open(gridContainer);
            }, RoutingStrategies.Bubble, false);

            var tabScroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = tabStrip
            };
            var addPackBtn = new Button
            {
                Classes = { "chip" },
                Content = "+",
                Padding = new Thickness(9, 0),
                FontWeight = FontWeight.Bold
            };
            ToolTip.SetTip(addPackBtn, "新建自定义表情标签页");
            addPackBtn.Click += (_, _) => BeginCreatePackPrompt();

            var manageBtn = new Button { Classes = { "chip" }, Content = "管理" };
            ToolTip.SetTip(manageBtn, "打开完整表情库管理");
            manageBtn.Click += (_, _) =>
            {
                flyout.Hide();
                OpenStickerManager();
            };

            var packBar = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 4,
                Children = { tabScroll, addPackBtn, manageBtn }
            };
            Grid.SetColumn(addPackBtn, 1);
            Grid.SetColumn(manageBtn, 2);

            var content = new Grid
            {
                Width = 420,
                Height = 448,
                RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
                RowSpacing = 8,
                Margin = new Thickness(12),
                Children = { promptBar, list, packBar, statusText }
            };
            Grid.SetRow(list, 1);
            Grid.SetRow(packBar, 2);
            Grid.SetRow(statusText, 3);

            flyout.Content = new Border
            {
                Background = PryVisualTheme.Get("Popup"),
                BorderBrush = PryVisualTheme.Get("FloatingBorder"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 28, Color = Color.Parse("#30000000") }),
                Child = content
            };

            _lastStickerPickerTab = activeTabKey;
            RenderTabs();
            RenderGrid();
            flyout.ShowAt(anchor);
        }
        catch (Exception ex) { await ShowNoticeAsync("表情加载失败", ex); }
    }

    private void OpenStickerManager(string? selectStickerId = null)
    {
        var manager = new PryMessengerStickerWindow(_api, _bitmaps, selectStickerId);
        manager.CloseRequested += async () =>
        {
            CloseWorkspacePage();
            if (manager.Changed)
            {
                try
                {
                    var updated = await _api.GetStickersAsync();
                    _stickers.Clear();
                    _stickers.AddRange(updated.Where(item => item.Enabled));
                }
                catch { }
            }
        };
        ShowWorkspacePage("表情管理", manager);
    }

    private void ShowCharacters_Click(object? sender, RoutedEventArgs e)
    {
        SetActiveNav(CharactersNavButton);
        var page = new PryMessengerCharacterWindow(_api, _replyEngine == "narrator", _bitmaps);
        page.CloseRequested += async () =>
        {
            CloseWorkspacePage();
            try
            {
                var updated = await _api.GetCharactersAsync();
                _characters.Clear();
                _characters.AddRange(updated);
                foreach (var c in _characters) _bitmaps.Invalidate(c.AvatarUrl);
                if (_character is not null)
                    _character = FindCharacter(_character.Id) ?? _character;
                await ApplyCharacterAsync();
                ApplyRoomFilter(force: true);
                RebuildVisibleMessages();
            }
            catch { }
        };
        page.CharacterActivated += async character =>
        {
            _character = character;
            _bitmaps.Invalidate(character.AvatarUrl);
            if (!_characters.Any(c => c.Id == character.Id)) _characters.Add(character);
            await ApplyCharacterAsync();
            CloseWorkspacePage();
            await CreateConversationAsync(character);
        };
        ShowWorkspacePage("角色与好友", page);
    }

    private void ShowMemories_Click(object? sender, RoutedEventArgs e)
    {
        if (_character is null) return;
        SetActiveNav(MemoriesNavButton);
        ShowWorkspacePage($"{_character.Name} 的长期记忆", new PryMessengerMemoryWindow(_api, _character, _replyEngine == "narrator"));
    }

    private void OpenSettings_Click(object? sender, RoutedEventArgs e)
        => OpenSettings(PrySettingsSection.Appearance);

    private void OpenSettings(PrySettingsSection initialSection = PrySettingsSection.Appearance)
    {
        SetActiveNav(SettingsNavButton);
        var page = new PryMessengerSettingsWindow(_api, _character?.Id, _conversationId, _petRegistry, initialSection);
        page.SectionChanged += section =>
            WorkspacePageTitle.Text = section == PrySettingsSection.Profile ? "个人资料" : "设置与后台管理";
        page.StorageRestartRequested += async () =>
        {
            CloseWorkspacePage();
            if (StorageRestartRequested is not null) await StorageRestartRequested.Invoke();
        };
        page.CloseRequested += async () =>
        {
            if (page.Saved)
            {
                var previousBg = _preferences?.BackgroundUrl;
                var previousAvatar = _preferences?.UserAvatarUrl;
                _preferences = await _api.GetPreferencesAsync();
                _bitmaps.Invalidate(previousBg);
                _bitmaps.Invalidate(previousAvatar);
                _bitmaps.Invalidate(_preferences.BackgroundUrl);
                _bitmaps.Invalidate(_preferences.UserAvatarUrl);
                await ApplyBackgroundAsync();
                ApplyChromeMaterial();
                await ApplyUserAvatarAsync();
                RebuildVisibleMessages();
                DesktopPetPreferencesChanged?.Invoke(_preferences.DesktopPet);
                try { UpdateConnectionIndicator(await _api.GetRuntimeAsync()); }
                catch { }
            }
            if (page.Saved && page.LayoutChanged) await ShowRestartPromptAsync();
            else CloseWorkspacePage();
        };
        ShowWorkspacePage(initialSection == PrySettingsSection.Profile ? "个人资料" : "设置与后台管理", page);
    }

    private async Task ShowRestartPromptAsync()
    {
        CloseWorkspacePage();
        var result = await PryMessengerConfirmDialog.ShowAsync(this, "切换窗口样式", "窗口样式已经保存",
            "切换窗口样式需要重启前端窗口。聊天后端和已经加载的本地模型会保持运行。",
            [new("later", "稍后重启"), new("restart", "立即重启前端", Primary: true)],
            _preferences?.Theme.AccentColor ?? "#5B8CFF");
        if (result == "restart" && RestartRequested is not null) await RestartRequested.Invoke();
    }

    private void ShowChats_Click(object? sender, RoutedEventArgs e) { SetActiveNav(ChatsNavButton); CloseWorkspacePage(false); ComposerTextBox.Focus(); }
    private void ShowWorkspacePage(string title, Control content)
    {
        SetCompanionDrawerOpen(false);
        WorkspacePageTitle.Text = title;
        WorkspacePageContent.Content = content;
        WorkspacePage.IsVisible = true;
        WorkspacePage.Focusable = true;
        WorkspacePage.Focus();
        UiMotion.AnimateFadeSlide(WorkspacePage, fromY: 8, durationMs: 180);
    }
    private void CloseWorkspacePage_Click(object? sender, RoutedEventArgs e) => CloseWorkspacePage();
    private void CloseWorkspacePage(bool selectChats = true)
    {
        WorkspacePage.IsVisible = false;
        WorkspacePageContent.Content = null;
        if (selectChats) SetActiveNav(ChatsNavButton);
    }
    private void SetActiveNav(Button active)
    {
        foreach (var (button, pill) in new[]
        {
            (ChatsNavButton, ChatsActivePill),
            (CharactersNavButton, CharactersActivePill),
            (MemoriesNavButton, MemoriesActivePill),
            (SettingsNavButton, SettingsActivePill)
        })
        {
            var selected = ReferenceEquals(button, active);
            button.Classes.Set("active", selected);
            pill.IsVisible = selected;
        }
    }

    private void ToggleSidebar_Click(object? sender, RoutedEventArgs e) => SetSidebarOpen(_sidebarCollapsed);
    private void HistoryBackdrop_PointerPressed(object? sender, PointerPressedEventArgs e) => SetSidebarOpen(false);
    private void SetSidebarOpen(bool open)
    {
        if (!_sidebarCollapsed == open) return;
        _sidebarCollapsed = !open;
        HistoryButton.Classes.Set("active", open);
        UpdateHistoryLayout();
        if (open)
        {
            UiMotion.AnimateFadeSlide(ConversationSurface, fromY: 0, fromX: -14, durationMs: 180);
            ConversationSearchBox.Focus();
        }
        else if (!WorkspacePage.IsVisible) ComposerTextBox.Focus();
    }

    private void ToggleCompanionDrawer_Click(object? sender, RoutedEventArgs e) => SetCompanionDrawerOpen(!CompanionDrawer.IsVisible);
    private void SetCompanionDrawerOpen(bool open)
    {
        if (CompanionDrawer.IsVisible == open) return;
        CompanionDrawer.IsVisible = open;
        CompanionDrawerButton.Classes.Set("active", open);
        if (open)
        {
            UiMotion.AnimateFadeSlide(CompanionDrawer, fromY: 0, fromX: 24, durationMs: 190);
            _ = RefreshCompanionDrawerActionsAsync();
        }
        _ = ReportActivityAsync();
    }

    private async Task RefreshCompanionDrawerActionsAsync()
    {
        DrawerActionsWrap.Children.Clear();
        DrawerActionsSection.IsVisible = false;
        if (_character is not { Id: { Length: > 0 } characterId }) return;
        try
        {
            var profile = await _api.GetInteractionProfileAsync(characterId);
            if (characterId != _character?.Id) return;
            var enabled = profile.Actions.Where(x => x.Enabled).ToArray();
            if (enabled.Length == 0) return;
            foreach (var action in enabled)
            {
                var chip = new Button
                {
                    Content = action.DisplayName, Classes = { "starter-chip" },
                    Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(12, 5), FontSize = 12
                };
                chip.Click += async (_, _) => await ExecuteInteractionAsync(action.Id);
                DrawerActionsWrap.Children.Add(chip);
            }
            DrawerActionsSection.IsVisible = true;
        }
        catch { }
    }

    private async void DrawerPoke_Click(object? sender, RoutedEventArgs e)
    {
        UiMotion.AnimatePokeBounce(CharacterAvatar);
        await ExecuteInteractionAsync("poke");
    }
    private void DesktopPetToggle_Click(object? sender, RoutedEventArgs e) => ToggleDesktopPetRequested?.Invoke();
    private void DrawerOpenProactive_Click(object? sender, RoutedEventArgs e)
    {
        if (_character is null || _conversationId is null) return;
        ShowWorkspacePage("主动话题", new ProactiveSettingsPanel(_api, _character.Id, _conversationId, _replyEngine == "narrator"));
    }
    private void DrawerOpenFollowups_Click(object? sender, RoutedEventArgs e)
    {
        if (_character is null || _conversationId is null || _replyEngine != "narrator") return;
        var panel = new NarrativeFollowupPanel(_api, _conversationId);
        panel.OpenContactSettings += () => ShowWorkspacePage("主动话题", new ProactiveSettingsPanel(_api, _character.Id, _conversationId, narrator: true));
        ShowWorkspacePage("稍后续聊计划", panel);
    }
    private void DrawerOpenStickers_Click(object? sender, RoutedEventArgs e) => OpenStickerManager();
    private async void DrawerPinRoom_Click(object? sender, RoutedEventArgs e)
    {
        if (_rooms.FirstOrDefault(r => r.Id == _conversationId) is not { } room) return;
        await RunConversationMutationAsync("无法更新置顶状态", async () =>
        {
            await _api.UpdateConversationAsync(room.Id, new UpdateConversationRequest(null, !room.IsPinned, null));
            await RefreshRoomsWithoutSwitchAsync();
        });
    }
    private async void DrawerDeleteRoom_Click(object? sender, RoutedEventArgs e)
    {
        if (_rooms.FirstOrDefault(r => r.Id == _conversationId) is not { } room) return;
        var result = await PryMessengerConfirmDialog.ShowAsync(this, "删除对话", $"确定永久删除「{room.Title}」吗？",
            "删除后该对话的聊天记录将无法恢复。",
            [new("cancel", "取消"), new("delete", "永久删除", Destructive: true)], AccentColor);
        if (result == "delete")
        {
            SetCompanionDrawerOpen(false);
            await DeleteRoomAsync(room);
        }
    }

    // Sidebar splitter resizing using existing SidebarResizeState
    private void SidebarResize_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _sidebarResize.Begin(e.GetPosition(this).X, ConversationSurface.Width);
        e.Pointer.Capture(SidebarResizeGrip);
        e.Handled = true;
    }
    private void SidebarResize_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_sidebarResize.Active) return;
        _sidebarWidth = _sidebarResize.Move(e.GetPosition(this).X);
        ConversationSurface.Width = _sidebarWidth;
    }
    private void SidebarResize_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_sidebarResize.Active) return;
        _sidebarWidth = _sidebarResize.Complete();
        ConversationSurface.Width = _sidebarWidth;
        e.Pointer.Capture(null);
    }

    // Image Lightbox
    private void OpenLightbox(Bitmap bitmap)
    {
        AnimatedImagePlayer.Unbind(LightboxImage);
        LightboxImage.Source = bitmap;
        ImageLightbox.IsVisible = true;
        UiMotion.AnimateScaleIn(LightboxImage, 0.94, 180);
    }
    private void OpenLightbox(DecodedImageAsset media)
    {
        AnimatedImagePlayer.Bind(LightboxImage, media);
        ImageLightbox.IsVisible = true;
        UiMotion.AnimateScaleIn(LightboxImage, 0.94, 180);
    }
    private void CloseLightbox()
    {
        AnimatedImagePlayer.Unbind(LightboxImage);
        ImageLightbox.IsVisible = false;
        LightboxImage.Source = null;
    }
    private void CloseLightbox_Click(object? sender, RoutedEventArgs e) => CloseLightbox();
    private void CloseLightbox_PointerPressed(object? sender, PointerPressedEventArgs e) => CloseLightbox();

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) ToggleMaximize(); else BeginMoveDrag(e);
    }
    private void Minimize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object? sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void BeginResize(WindowEdge edge, PointerPressedEventArgs e) { if (WindowState == WindowState.Normal && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginResizeDrag(edge, e); }
    private void ResizeLeft_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginResize(WindowEdge.West, e);
    private void ResizeRight_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginResize(WindowEdge.East, e);
    private void ResizeTop_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginResize(WindowEdge.North, e);
    private void ResizeBottom_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginResize(WindowEdge.South, e);
    private void ResizeTopLeft_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginResize(WindowEdge.NorthWest, e);
    private void ResizeTopRight_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginResize(WindowEdge.NorthEast, e);
    private void ResizeBottomLeft_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginResize(WindowEdge.SouthWest, e);
    private void ResizeBottomRight_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginResize(WindowEdge.SouthEast, e);

    private void ShowEmptyError(string title, Exception error)
    {
        _renderedEntries.Clear();
        MessagePanel.Children.Clear();
        MessagePanel.Children.Add(PryUi.Section(new StackPanel
        {
            Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeight.SemiBold },
                NoticeContentFactory.Create(error).Content
            }
        }));
        MessageEmptyState.IsVisible = false;
    }

    private void CloseNotice() { NoticeOverlay.IsVisible = false; NoticeBodyHost.Content = null; }
    private void CloseNotice_Click(object? sender, RoutedEventArgs e) => CloseNotice();
    private void NoticeBackdrop_PointerPressed(object? sender, PointerPressedEventArgs e) => CloseNotice();

    private Task ShowNoticeAsync(string title, string detail)
    {
        NoticeTitleText.Text = title;
        NoticeBodyHost.Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, LineHeight = 21 };
        NoticeOverlay.IsVisible = true;
        UiMotion.AnimateScaleIn(NoticeCard, 0.95, 175);
        return Task.CompletedTask;
    }

    /// <summary>失败位点的唯一入口：标题说"哪件事没做成"，正文与技术详情一律由呈现层给，界面不再转述异常。</summary>
    private Task ShowNoticeAsync(string title, Exception error) => ShowNoticeAsync(title, PryErrorPresenter.Describe(error));

    private Task ShowNoticeAsync(string title, PryUserError error)
    {
        NoticeTitleText.Text = title;
        NoticeBodyHost.Content = NoticeContentFactory.Create(error).Content;
        NoticeOverlay.IsVisible = true;
        UiMotion.AnimateScaleIn(NoticeCard, 0.95, 175);
        return Task.CompletedTask;
    }

    internal Border CreateCompactDialogTextCard(Control content) => new()
    {
        Background = PryVisualTheme.Get("Card"), BorderBrush = PryVisualTheme.Get("Border"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(14), Padding = new Thickness(24), Child = content
    };

    internal static Grid CreateCompactDialogLayout(Control contentCard, Control actions)
    {
        var layout = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 16, Children = { contentCard, actions } };
        Grid.SetRow(actions, 1); return layout;
    }

    internal Control CreateThemedDialogSurface(Control content, bool transparentContent = false,
        Action<Image?, Border?>? captureBackground = null)
    {
        var dim = new Border { Background = PryVisualTheme.Get("Canvas") };
        captureBackground?.Invoke(null, dim);
        return new Grid { Background = PryVisualTheme.Get("Canvas"), Children = { dim, content } };
    }
}
