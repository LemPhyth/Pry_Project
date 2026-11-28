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
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;
using Pry.App.Services;

namespace Pry.App;

public sealed partial class PryMessengerWindow : Window, IPryMainWindow, IMessengerStreamSurface
{
    private readonly PryBackendClient _api;
    private readonly NarrativeFollowupActions _followups;
    private readonly NarrativeFeedbackActions _feedback;
    private readonly MessengerTurnStatus _turnStatus = new();
    private string _replyEngine = "narrator";
    private readonly List<ConversationRoom> _rooms = [];
    private readonly List<CharacterSummaryResponse> _characters = [];
    private readonly List<MediaAssetResponse> _attachments = [];
    private readonly List<StickerResponse> _stickers = [];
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
    private bool _sidebarCollapsed = true;
    private WaveInEvent? _waveInput;
    private WaveFileWriter? _waveWriter;
    private TaskCompletionSource? _recordingStopped;
    private string? _recordingPath;
    private bool _speechBusy;
    private long _roomRevision;
    private long _roomsLoadRevision;
    public event Action<long>? UnreadChanged;

    public PryMessengerWindow() : this(PryBackendClient.Unattached()) { }

    public PryMessengerWindow(PryBackendClient api)
    {
        _api = api;
        _followups = new(api);
        _feedback = new(api);
        // 后端被换掉之后命令面自己会接回来，但事件流的 Runner 早在端口空窗里按退避走到终止就返回了，
        // 此后没有任何一条路会再订阅——"重启后端后还能不能说上话"缺的就是这一句。令牌怎么换的界面不参与判断。
        _api.SessionRestored = () => Dispatcher.UIThread.Post(ReArmEventStream);
        InitializeComponent();
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        ComposerTextBox.AddHandler(KeyDownEvent, Composer_KeyDown, RoutingStrategies.Tunnel);
        InitializeCompanionExperience();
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
    public string AccentColor => _preferences?.Theme.AccentColor ?? "#6C63FF";
    public event Func<Task>? RestartRequested;

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public async Task PrepareForExitAsync(bool stopModelService)
    {
        _allowClose = true;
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
            _characters.AddRange(await _api.GetCharactersAsync());
            _stickers.AddRange(await _api.GetStickersAsync());
            _character = FindCharacter(_preferences.SelectedCharacterId) ?? _characters.FirstOrDefault();
            await ApplyCharacterAsync();
            await RefreshRoomsAsync(_preferences.ActiveConversationId);
            if (_conversationId is null) await CreateConversationAsync();
            var runtime = await _api.GetRuntimeAsync();
            HeaderConnectionText.Text = runtime.State == "ready" ? "" : "· 模型服务未就绪（请到设置检查）";
            ConnectionDot.Fill = PryVisualTheme.Get(runtime.State == "ready" ? "Accent" : "Warning");
            UpdateShortcutHint();
            LoadingOverlay.IsVisible = false;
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

    private CharacterSummaryResponse? FindCharacter(string? id) =>
        _characters.FirstOrDefault(item => item.Id == id);

    private async Task ApplyBackgroundAsync()
    {
        var revision = ++_backgroundRevision;
        AppBackgroundImage.Source = null; AppBackgroundImage.IsVisible = false;
        DefaultBrandBackground.IsVisible = false;
        if (_preferences?.BackgroundUrl is not { Length: > 0 } url) return;
        try
        {
            var content = await _api.DownloadAsync(url);
            if (revision != _backgroundRevision || url != _preferences?.BackgroundUrl) return;
            AppBackgroundImage.Source = new Bitmap(new MemoryStream(content.Bytes));
            AppBackgroundImage.Opacity = _preferences.Theme.BackgroundImageOpacity;
            AppBackgroundImage.Effect = _preferences.Theme.BackgroundBlurRadius > 0
                ? new BlurEffect { Radius = _preferences.Theme.BackgroundBlurRadius } : null;
            AppBackgroundImage.IsVisible = true;
            AmbientGlowOrb.IsVisible = false;
        }
        catch { ConversationStatusText.Text = "背景暂不可用，可在外观设置重新选择"; }
    }

    private void ApplyChromeMaterial()
    {
        PryVisualTheme.Apply(new ThemePreferences
        {
            ThemeMode = _preferences?.Theme.ThemeMode ?? "system",
            AccentColor = _preferences?.Theme.AccentColor ?? "#7C4DA8"
        });
        Background = PryVisualTheme.Get("Canvas");
        Foreground = PryVisualTheme.Get("Text");
        AmbientCanvasBackdrop.Background = PryVisualTheme.Get("Canvas");
        AmbientGlowOrb.Fill = PryVisualTheme.Get("AmbientGlow");
        AmbientGlowOrb.IsVisible = !AppBackgroundImage.IsVisible;
        TitleBarSurface.Background = Brushes.Transparent;
        NavigationSurface.Background = PryVisualTheme.Get("FloatingSurface");
        NavigationSurface.BorderBrush = PryVisualTheme.Get("FloatingBorder");
        ConversationSurface.Background = PryVisualTheme.Get("FloatingSurface");
        ConversationSurface.BorderBrush = PryVisualTheme.Get("FloatingBorder");
        ChatSurface.Background = Brushes.Transparent;
        ChatHeaderSurface.Background = Brushes.Transparent;
        ComposerSurface.Background = PryVisualTheme.Get("ComposerSurface");
        ComposerSurface.BorderBrush = PryVisualTheme.Get("FloatingBorder");
        ChatBackdropVeil.Opacity = _preferences?.Theme.BackgroundDimOpacity ?? 0;
        UpdateShortcutHint();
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
        var initial = name.FirstOrDefault().ToString();
        CharacterNameText.Text = name;
        CharacterAvatarFallback.Text = initial;
        HeroAvatarFallback.Text = initial;
        HeroCharacterTitle.Text = $"{name}，此刻在这里陪你。";
        CharacterAvatarImage.Source = null;
        CharacterAvatarImage.IsVisible = false;
        CharacterAvatarFallback.IsVisible = true;
        HeroAvatarImage.Source = null;
        HeroAvatarImage.IsVisible = false;
        HeroAvatarFallback.IsVisible = true;
        if (_character?.AvatarUrl is not { Length: > 0 } avatarUrl) return;
        try
        {
            var content = await _api.DownloadAsync(avatarUrl);
            if (characterId != _character?.Id) return;
            var bitmap = new Bitmap(new MemoryStream(content.Bytes));
            CharacterAvatarImage.Source = bitmap;
            CharacterAvatarImage.IsVisible = true;
            CharacterAvatarFallback.IsVisible = false;
            HeroAvatarImage.Source = bitmap;
            HeroAvatarImage.IsVisible = true;
            HeroAvatarFallback.IsVisible = false;
        }
        catch { }
    }

    private async Task RefreshRoomsAsync(string? preferredId = null)
    {
        var loadRevision = ++_roomsLoadRevision;
        var rooms = await _api.GetConversationsAsync();
        if (loadRevision != _roomsLoadRevision) return;
        _rooms.Clear();
        _rooms.AddRange(rooms.OrderByDescending(room => room.IsPinned).ThenByDescending(room => room.UpdatedAt));
        ConversationCountText.Text = _rooms.Count == 0 ? "还没有私人对话" : $"{_rooms.Count} 个私人对话";
        ApplyRoomFilter();
        var target = _rooms.FirstOrDefault(room => room.Id == preferredId)
                     ?? _rooms.FirstOrDefault(room => room.Id == _conversationId)
                     ?? _rooms.FirstOrDefault();
        if (target is not null) await OpenRoomAsync(target);
    }

    private void ApplyRoomFilter()
    {
        var query = ConversationSearchBox.Text?.Trim();
        var visible = string.IsNullOrWhiteSpace(query)
            ? _rooms
            : _rooms.Where(room => room.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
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
        var title = new TextBlock { Text = room.Title, Foreground = Pry.App.Services.PryVisualTheme.Get("Text"), FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var titleEditor = new TextBox { Text = room.Title, IsVisible = false, MaxLength = 80, Padding = new Thickness(5, 1), MinHeight = 26 };
        var titleArea = new Grid { Children = { title, titleEditor } };
        var identity = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                titleArea,
                new TextBlock { Text = ConversationPreviewText.Format(room), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Pry.App.Services.PryVisualTheme.Get("Muted"), FontSize = 12 }
            }
        };
        var meta = new StackPanel
        {
            Spacing = 5, HorizontalAlignment = HorizontalAlignment.Right,
            Children =
            {
                new TextBlock { Text = (room.LastMessageAt ?? room.UpdatedAt).LocalDateTime.ToString("HH:mm"), Foreground = Pry.App.Services.PryVisualTheme.Get("Muted"), FontSize = 12 },
                new TextBlock { Text = room.IsPinned ? "置顶" : "", Foreground = Pry.App.Services.PryVisualTheme.Get("Accent"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right }
            }
        };
        if (room.UnreadCount > 0) meta.Children.Add(new TextBlock { Text = $"{room.UnreadCount} 未读", FontSize = 12,
            Foreground = PryVisualTheme.Get("Accent"), FontWeight = FontWeight.SemiBold });
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(12, 12) };
        Grid.SetColumn(meta, 1);
        layout.Children.Add(identity); layout.Children.Add(meta);
        var item = new ListBoxItem { Tag = room, Content = layout };
        async Task CommitRenameAsync()
        {
            var value = titleEditor.Text?.Trim();
            titleEditor.IsVisible = false; title.IsVisible = true;
            if (string.IsNullOrWhiteSpace(value) || value == room.Title) return;
            await RunConversationMutationAsync("无法重命名会话", async () =>
            {
                await _api.UpdateConversationAsync(room.Id, new UpdateConversationRequest(value, null, null));
                await RefreshRoomsWithoutSwitchAsync();
            });
        }
        void BeginRename()
        {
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
            else if (args.Key == Key.Escape) { args.Handled = true; titleEditor.IsVisible = false; title.IsVisible = true; }
        };
        titleEditor.LostFocus += async (_, _) => { if (titleEditor.IsVisible) await CommitRenameAsync(); };
        var rename = new MenuItem { Header = "重命名" };
        rename.Click += (_, _) => Dispatcher.UIThread.Post(BeginRename, DispatcherPriority.Input);
        var pin = new MenuItem { Header = room.IsPinned ? "取消置顶" : "置顶会话" };
        pin.Click += async (_, _) => { await _api.UpdateConversationAsync(room.Id, new UpdateConversationRequest(null, !room.IsPinned, null)); await RefreshRoomsWithoutSwitchAsync(); };
        var confirmDelete = new MenuItem { Header = "确认永久删除" };
        confirmDelete.Click += async (_, _) => await DeleteRoomAsync(room);
        var delete = new MenuItem { Header = "删除会话", Foreground = Pry.App.Services.PryVisualTheme.Get("Error"), ItemsSource = new[] { confirmDelete } };
        item.ContextMenu = new ContextMenu { ItemsSource = new[] { rename, pin, delete } };
        item.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (!args.GetCurrentPoint(item).Properties.IsRightButtonPressed) return;
            args.Handled = true; item.ContextMenu?.Open(item);
        }, RoutingStrategies.Tunnel, true);
        return item;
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
        _visibleMessages = [];
        NewMessagesButton.IsVisible = false;
        _ = ReportActivityAsync();
        ConversationTitleText.Text = room.Title;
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
        _composer.SetReplyBusy(runtimeState.Started && runtimeState.Phase is not (null or "Idle" or "Suspended"));
        ConversationTitleText.Text = room.Title;
        await ReloadMessagesAsync(room.Id, revision);
        if (revision != _roomRevision) return;
        StartEventStream(room.Id, revision);
    }

    private async Task ReloadMessagesAsync(string roomId, long revision, bool preservePosition = false)
    {
        var loadRevision = ++_messageLoadRevision;
        var follow = !preservePosition || IsAtMessageBottom();
        var offset = MessageScroll.Offset;
        var messages = await _api.GetMessagesAsync(roomId, 300);
        if (loadRevision != _messageLoadRevision || revision != _roomRevision || roomId != _conversationId) return;
        follow = !preservePosition || IsAtMessageBottom();
        offset = MessageScroll.Offset;
        _updatingTimeline = true;
        _visibleMessages = messages;
        MessagePanel.Children.Clear();
        foreach (var message in messages) MessagePanel.Children.Add(CreateMessageRow(message));
        MessageEmptyState.IsVisible = messages.Count == 0;
        ConversationStatusText.Text = _turnStatus.History(_sending);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (loadRevision != _messageLoadRevision || revision != _roomRevision) return;
            if (follow) { MessageScroll.ScrollToEnd(); NewMessagesButton.IsVisible = false; }
            else { MessageScroll.Offset = offset; NewMessagesButton.IsVisible = true; }
            _updatingTimeline = false;
            _ = MarkVisibleReadAsync();
        }, DispatcherPriority.Background);
    }

    private Control CreateMessageRow(ChatMessage message)
    {
        if (message.Role == ChatRole.System)
            return new TextBlock { Text = message.Content, Foreground = Pry.App.Services.PryVisualTheme.Get("Muted"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var isUser = message.Role == ChatRole.User;
        var content = new StackPanel { Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(message.Content))
            content.Children.Add(new TextBlock { Text = message.Content, Foreground = PryVisualTheme.Get("Text"), TextWrapping = TextWrapping.Wrap, FontSize = 15, LineHeight = 24 });
        var mediaUrl = message.StickerId is { Length: > 0 } stickerId
            ? _stickers.FirstOrDefault(item => item.Id == stickerId)?.ContentUrl
            : message.ImagePath;
        if (!string.IsNullOrWhiteSpace(mediaUrl))
        {
            var image = new Image { MaxWidth = 360, MaxHeight = 280, Stretch = Stretch.Uniform, IsVisible = false };
            content.Children.Add(image);
            _ = LoadMessageImageAsync(image, mediaUrl);
        }
        var bubble = new Border
        {
            MaxWidth = isUser ? 540 : 620,
            Padding = new Thickness(16, 12),
            CornerRadius = isUser ? new CornerRadius(18, 18, 6, 18) : new CornerRadius(18, 18, 18, 6),
            Background = isUser ? PryVisualTheme.Get("UserBubble") : PryVisualTheme.Get("AssistantBubble"),
            BorderBrush = isUser ? PryVisualTheme.Get("UserBorder") : PryVisualTheme.Get("AssistantBorder"),
            BorderThickness = new Thickness(1),
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 2, Blur = 10, Color = Color.Parse("#14000000") }),
            Child = content
        };
        var stack = new StackPanel
        {
            Spacing = 4, HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Children =
            {
                new TextBlock { Text = $"{(isUser ? "你" : _character?.Name ?? "Pry")}  ·  {message.CreatedAt.LocalDateTime:HH:mm}", Foreground = PryVisualTheme.Get("Muted"), FontSize = 11, Margin = new Thickness(4, 0), HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left },
                bubble
            }
        };
        stack.ContextMenu = CreateMessageMenu(message, isUser);
        if (isUser) return stack;
        var avatar = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(18),
            Background = PryVisualTheme.Get("Selection"),
            BorderBrush = PryVisualTheme.Get("FloatingBorder"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 18, 0, 0),
            Child = CharacterAvatarImage.Source is { } source
                ? new Image { Source = source, Stretch = Stretch.UniformToFill }
                : new TextBlock { Text = (_character?.Name ?? "P").FirstOrDefault().ToString(), FontSize = 14, FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        Grid.SetColumn(stack, 1); row.Children.Add(avatar); row.Children.Add(stack);
        return row;
    }

    private async Task LoadMessageImageAsync(Image image, string relativeUrl)
    {
        try
        {
            var downloaded = await _api.DownloadAsync(relativeUrl);
            var bitmap = new Bitmap(new MemoryStream(downloaded.Bytes));
            await Dispatcher.UIThread.InvokeAsync(() => { image.Source = bitmap; image.IsVisible = true; });
        }
        catch { }
    }

    private ContextMenu CreateMessageMenu(ChatMessage message, bool isUser)
    {
        var primary = new MenuItem { Header = isUser ? "从这里重新编辑" : "重新生成这条回复" };
        var remove = new MenuItem { Header = "删除消息" };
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
        return new ContextMenu { ItemsSource = items };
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
        if (_conversationId is not { Length: > 0 } room) return;
        StartEventStream(room, _roomRevision);
    }

    private async Task ObserveEventsAsync(string roomId, long revision, CancellationToken token)
    {
        var runner = new ConversationEventStreamRunner(
            (after, cancellation) => _api.ReadEventsAsync(roomId, after, cancellation));
        // 窗口侧只留"怎么做到"：把四个回调的判定交给控制器，本类只实现那五个动作。
        new MessengerEventStreamController(roomId, revision, () => _roomRevision, this).Attach(runner);
        await runner.RunAsync(token);
    }

    async Task IMessengerStreamSurface.RefreshHistoryAsync(string roomId, long revision)
        => await Dispatcher.UIThread.InvokeAsync(() => ReloadMessagesAsync(roomId, revision, true));

    async Task IMessengerStreamSurface.RefreshRoomsAsync()
        => await Dispatcher.UIThread.InvokeAsync(async () => await RefreshRoomsWithoutSwitchAsync());

    void IMessengerStreamSurface.SetSending(bool sending) => Dispatcher.UIThread.Post(() => SetSending(sending));

    void IMessengerStreamSurface.SetStatusText(string text)
        => Dispatcher.UIThread.Post(() => ConversationStatusText.Text = text);

    void IMessengerStreamSurface.ShowTurnState(string? state) => Dispatcher.UIThread.Post(() => UpdateTurnState(state));

    void IMessengerStreamSurface.ShowTurnOutcome(string text) => Dispatcher.UIThread.Post(() =>
    {
        _turnStatus.Outcome(text);
        ConversationStatusText.Text = text;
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
    }

    private async void TurnError_Click(object? sender, RoutedEventArgs e)
    {
        if (_turnStatus.LastError is { } error) await ShowNoticeAsync(error.Headline, error);
    }

    private void UpdateTurnState(string? state)
    {
        var busy = state is not null && !state.Equals("Idle", StringComparison.OrdinalIgnoreCase);
        SetSending(busy);
        ConversationStatusText.Text = _turnStatus.Phase(state);
        TurnErrorButton.IsVisible = _turnStatus.LastError is not null;
    }

    private void SetSending(bool value)
    {
        _composer.SetReplyBusy(value);
    }

    private void UpdateComposerAvailability()
    {
        // Role generation and an in-flight HTTP receipt are different ownerships.
        // New input may interrupt a reply, but the same submission must not be repeated.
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
            if (revision == _roomRevision) await ReloadMessagesAsync(room, revision);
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
        _rooms.Clear(); _rooms.AddRange(rooms.OrderByDescending(room => room.IsPinned).ThenByDescending(room => room.UpdatedAt));
        ConversationCountText.Text = $"{_rooms.Count} 个对话 · {unread.TotalUnreadCount} 条未读";
        HistoryButton.Content = unread.TotalUnreadCount > 0 ? $"历史 · {unread.TotalUnreadCount}" : "历史对话";
        UnreadChanged?.Invoke(unread.TotalUnreadCount);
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
            if (!_sidebarCollapsed) SetSidebarOpen(false);
        }
        catch (Exception ex) { await ShowNoticeAsync("无法打开对话", ex); }
    }

    private void ConversationSearch_TextChanged(object? sender, TextChangedEventArgs e) => ApplyRoomFilter();
    private async void NewConversation_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) anchor = NewConversationButton;
        try
        {
            var characters = await _api.GetCharactersAsync();
            _characters.Clear(); _characters.AddRange(characters);
            if (characters.Count == 0) { await ShowNoticeAsync("还没有角色", "请先创建一张角色卡，再开始新的会话。"); return; }
            var list = new StackPanel { Spacing = 5 };
            var choiceButtons = new List<Button>();
            var flyout = new Flyout { Placement = PlacementMode.Bottom, FlyoutPresenterClasses = { "sticker-flyout" } };
            foreach (var character in characters)
            {
                var avatar = new Image { Width = 42, Height = 42, Stretch = Stretch.UniformToFill, IsVisible = false };
                var fallback = new TextBlock { Text = character.Name.FirstOrDefault().ToString(), FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var avatarHost = new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(12), Background = Pry.App.Services.PryVisualTheme.Get("Button"), ClipToBounds = true, Child = new Grid { Children = { fallback, avatar } } };
                var label = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = character.Name, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = character.CardName, Foreground = Pry.App.Services.PryVisualTheme.Get("Muted"), FontSize = 12 } } };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 11, Children = { avatarHost, label } }; Grid.SetColumn(label, 1);
                var button = new Button { Width = 278, Padding = new Thickness(10, 8), Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = character.Id == _character?.Id ? Pry.App.Services.PryVisualTheme.Get("Selection") : Brushes.Transparent, Content = row };
                button.Classes.Add("character-choice");
                button.Click += async (_, _) => { flyout.Hide(); _character = character; await ApplyCharacterAsync(); await CreateConversationAsync(character); };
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
                if (!string.IsNullOrWhiteSpace(character.AvatarUrl)) _ = LoadCharacterChoiceAvatarAsync(avatar, fallback, character.AvatarUrl);
            }
            var content = new StackPanel { Margin = new Thickness(12), Spacing = 10, Children = { new TextBlock { Text = "选择聊天角色", FontSize = 16, FontWeight = FontWeight.SemiBold }, new ScrollViewer { MaxHeight = 360, Content = list } } };
            flyout.Content = new Border { Width = 320, Background = Pry.App.Services.PryVisualTheme.Get("Card"), BorderBrush = Pry.App.Services.PryVisualTheme.Get("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Child = content };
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

    private async Task LoadCharacterChoiceAvatarAsync(Image image, TextBlock fallback, string url)
    {
        try { var content = await _api.DownloadAsync(url); image.Source = new Bitmap(new MemoryStream(content.Bytes)); image.IsVisible = true; fallback.IsVisible = false; }
        catch { }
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
        if (e.Key == Key.Escape && !_sidebarCollapsed)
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

    private async Task RunConversationMutationAsync(string errorTitle, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex)
        {
            await ShowNoticeAsync(errorTitle, ex);
        }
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
            _waveInput.StartRecording(); VoiceButton.Content = "■"; VoiceButton.Classes.Add("active"); ConversationStatusText.Text = "正在录音，再次点击结束";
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
        _recordingPath = null; _recordingStopped = null; _speechBusy = false; VoiceButton.Content = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons"), Text = "\uE720", FontSize = 16 }; VoiceButton.Classes.Remove("active"); VoiceButton.IsEnabled = true;
        if (!_sending) ConversationStatusText.Text = _turnStatus.History(false);
        return Task.CompletedTask;
    }

    private void UpdateAttachmentButton()
    {
        _composer.DraftChanged(userEdit: false);
        AttachButton.Content = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons"), Text = "\uE723", FontSize = 16 };
        ToolTip.SetTip(AttachButton, _attachments.Count == 0 ? "添加附件" : $"已添加 {_attachments.Count} 个附件");
        AttachmentDraftPanel.Children.Clear();
        foreach (var attachment in _attachments.ToArray())
        {
            var remove = new Button { Content = "×", FontSize = 12, Width = 24, Height = 24, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            remove.Click += (_, _) => { _attachments.Remove(attachment); UpdateAttachmentButton(); };
            var preview = new Grid { Width = attachment.Kind.Equals("Image", StringComparison.OrdinalIgnoreCase) ? 86 : 150, Height = 58, Margin = new Thickness(0, 0, 7, 5) };
            var background = new Border { Background = Pry.App.Services.PryVisualTheme.Get("Card"), BorderBrush = Pry.App.Services.PryVisualTheme.Get("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(8), Child = new TextBlock { Text = attachment.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Bottom } };
            preview.Children.Add(background); preview.Children.Add(remove); AttachmentDraftPanel.Children.Add(preview);
            if (attachment.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) _ = LoadAttachmentPreviewAsync(background, attachment.DownloadUrl);
        }
        AttachmentDraftPanel.IsVisible = _attachments.Count > 0;
    }

    private async Task LoadAttachmentPreviewAsync(Border host, string url)
    {
        try
        {
            var content = await _api.DownloadAsync(url);
            var image = new Image { Source = new Bitmap(new MemoryStream(content.Bytes)), Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
            await Dispatcher.UIThread.InvokeAsync(() => { host.Padding = new Thickness(0); host.ClipToBounds = true; host.Child = image; });
        }
        catch { }
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
        ".txt" or ".md" => "text/plain", ".csv" => "text/csv", ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => "application/octet-stream"
    };

    private async void Sticker_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) return;
        try
        {
            var stickers = (await _api.GetStickersAsync()).Where(item => item.Enabled).ToArray();
            _stickers.Clear(); _stickers.AddRange(stickers);
            if (stickers.Length == 0) { await ShowNoticeAsync("没有可用表情", "可以稍后在内容管理中导入表情。"); return; }
            var grid = new WrapPanel { Orientation = Orientation.Horizontal };
            var flyout = new Flyout { Placement = PlacementMode.Top, FlyoutPresenterClasses = { "sticker-flyout" } };
            void Render(StickersView view)
            {
                grid.Children.Clear();
                foreach (var sticker in stickers.Where(item => view == StickersView.All || view == StickersView.BuiltIn && item.Source == StickerSource.BuiltIn || view == StickersView.User && item.Source == StickerSource.User))
                {
                    var image = new Image { Width = 72, Height = 72, Stretch = Stretch.Uniform };
                    var button = new Button { Width = 84, Height = 84, Margin = new Thickness(3), Padding = new Thickness(6), Content = image, Background = Brushes.Transparent };
                    ToolTip.SetTip(button, string.IsNullOrWhiteSpace(sticker.Name) ? "表情" : sticker.Name);
                    button.Click += async (_, _) => { flyout.Hide(); await SendAsync(sticker.Id); };
                    grid.Children.Add(button); _ = LoadMessageImageAsync(image, sticker.ContentUrl);
                }
            }
            var list = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Button ToolButton(string glyph, string tip) { var button = new Button { Classes = { "icon" }, Width = 34, Height = 34, Background = Brushes.Transparent, Content = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons"), Text = glyph, FontSize = 15 } }; ToolTip.SetTip(button, tip); return button; }
            var all = ToolButton("\uE76E", "全部表情"); var builtIn = ToolButton("\uE734", "内置表情"); var mine = ToolButton("\uE728", "我的表情"); var manage = ToolButton("\uE713", "管理表情");
            all.Click += (_, _) => Render(StickersView.All); builtIn.Click += (_, _) => Render(StickersView.BuiltIn); mine.Click += (_, _) => Render(StickersView.User);
            manage.Click += async (_, _) =>
            {
                flyout.Hide();
                var manager = new PryMessengerStickerWindow(_api);
                manager.CloseRequested += () => { CloseWorkspacePage(); Sticker_Click(StickerButton, new RoutedEventArgs()); };
                ShowWorkspacePage("管理表情", manager);
            };
            var packBar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto"), ColumnSpacing = 3, Children = { all, builtIn, mine, manage } }; Grid.SetColumn(builtIn, 1); Grid.SetColumn(mine, 2); Grid.SetColumn(manage, 4);
            var content = new Grid { Width = 380, Height = 420, RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 8, Margin = new Thickness(12), Children = { list, packBar } }; Grid.SetRow(packBar, 1);
            flyout.Content = new Border { Background = Pry.App.Services.PryVisualTheme.Get("Card"), BorderBrush = Pry.App.Services.PryVisualTheme.Get("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Child = content };
            Render(StickersView.All); flyout.ShowAt(anchor);
        }
        catch (Exception ex) { await ShowNoticeAsync("表情加载失败", ex); }
    }

    private enum StickersView { All, BuiltIn, User }

    private void ShowCharacters_Click(object? sender, RoutedEventArgs e)
    {
        SetActiveNav(CharactersNavButton);
        var page = new PryMessengerCharacterWindow(_api, _replyEngine == "narrator");
        page.CloseRequested += () => CloseWorkspacePage();
        page.CharacterActivated += async character => { _character = character; await ApplyCharacterAsync(); CloseWorkspacePage(); await CreateConversationAsync(); };
        ShowWorkspacePage("角色", page);
    }

    private void ShowMemories_Click(object? sender, RoutedEventArgs e)
    {
        if (_character is null) return;
        SetActiveNav(MemoriesNavButton);
        ShowWorkspacePage("长期记忆", new PryMessengerMemoryWindow(_api, _character, _replyEngine == "narrator"));
    }

    private void OpenSettings_Click(object? sender, RoutedEventArgs e)
    {
        SetSidebarOpen(false);
        SetActiveNav(SettingsNavButton);
        var page = new PryMessengerSettingsWindow(_api, _character?.Id, _conversationId);
        page.CloseRequested += async () =>
        {
            if (page.Saved)
            {
                _preferences = await _api.GetPreferencesAsync();
                await ApplyBackgroundAsync();
                ApplyChromeMaterial();
                try
                {
                    var runtime = await _api.GetRuntimeAsync();
                    HeaderConnectionText.Text = runtime.State == "ready" ? "" : "· 模型服务未就绪（请到设置检查）";
                    ConnectionDot.Fill = PryVisualTheme.Get(runtime.State == "ready" ? "Accent" : "Warning");
                }
                catch { }
            }
            if (page.Saved && page.LayoutChanged) await ShowRestartPromptAsync(); else CloseWorkspacePage();
        };
        ShowWorkspacePage("设置", page);
    }

    private async Task ShowRestartPromptAsync()
    {
        CloseWorkspacePage();
        var result = await PryMessengerConfirmDialog.ShowAsync(this, "切换窗口样式", "窗口样式已经保存",
            "切换窗口样式需要重启前端窗口。聊天后端和已经加载的本地模型会保持运行。",
            [new("later", "稍后重启"), new("restart", "立即重启前端", Primary: true)],
            _preferences?.Theme.AccentColor ?? "#6C63FF");
        if (result == "restart" && RestartRequested is not null) await RestartRequested.Invoke();
    }

    private void ShowChats_Click(object? sender, RoutedEventArgs e) { SetActiveNav(ChatsNavButton); CloseWorkspacePage(false); ComposerTextBox.Focus(); }
    private void ShowWorkspacePage(string title, Control content)
    {
        SetSidebarOpen(false);
        WorkspacePageTitle.Text = title; WorkspacePageContent.Content = content; WorkspacePage.IsVisible = true; WorkspacePage.Focusable = true; WorkspacePage.Focus();
    }
    private void CloseWorkspacePage_Click(object? sender, RoutedEventArgs e) => CloseWorkspacePage();
    private void CloseWorkspacePage(bool selectChats = true) { WorkspacePage.IsVisible = false; WorkspacePageContent.Content = null; if (selectChats) SetActiveNav(ChatsNavButton); }
    private void SetActiveNav(Button active)
    {
        foreach (var button in new[] { ChatsNavButton, CharactersNavButton, MemoriesNavButton, SettingsNavButton })
            button.Classes.Set("active", ReferenceEquals(button, active));
    }
    private void ToggleSidebar_Click(object? sender, RoutedEventArgs e) => SetSidebarOpen(_sidebarCollapsed);
    private void HistoryBackdrop_PointerPressed(object? sender, PointerPressedEventArgs e) => SetSidebarOpen(false);
    private void SetSidebarOpen(bool open)
    {
        if (!_sidebarCollapsed == open) return;
        _sidebarCollapsed = !open;
        HistoryButton.Classes.Set("active", open);
        UpdateHistoryLayout();
        if (open) ConversationSearchBox.Focus();
        else if (!WorkspacePage.IsVisible) ComposerTextBox.Focus();
    }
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
        MessagePanel.Children.Clear();
        MessagePanel.Children.Add(new StackPanel
        {
            Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold }, NoticeContentFactory.Create(error).Content }
        });
        MessageEmptyState.IsVisible = false;
    }

    private Task ShowNoticeAsync(string title, string detail)
    {
        var close = new Button { Content = "知道了", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => CloseWorkspacePage();
        var content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children = { new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap }, close } };
        ShowWorkspacePage(title, content);
        return Task.CompletedTask;
    }

    /// <summary>失败位点的唯一入口：标题说"哪件事没做成"，正文与技术详情一律由呈现层给，界面不再转述异常。</summary>
    private Task ShowNoticeAsync(string title, Exception error) => ShowNoticeAsync(title, PryErrorPresenter.Describe(error));

    private Task ShowNoticeAsync(string title, PryUserError error)
    {
        var close = new Button { Content = "知道了", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => CloseWorkspacePage();
        var content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children = { new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.SemiBold }, NoticeContentFactory.Create(error).Content, close } };
        ShowWorkspacePage(title, content);
        return Task.CompletedTask;
    }

    internal Border CreateCompactDialogTextCard(Control content) => new()
    {
        Background = Pry.App.Services.PryVisualTheme.Get("Card"), BorderBrush = Pry.App.Services.PryVisualTheme.Get("Border"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12), Padding = new Thickness(24), Child = content
    };

    internal static Grid CreateCompactDialogLayout(Control contentCard, Control actions)
    {
        var layout = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 16, Children = { contentCard, actions } };
        Grid.SetRow(actions, 1); return layout;
    }

    internal Control CreateThemedDialogSurface(Control content, bool transparentContent = false,
        Action<Image?, Border?>? captureBackground = null)
    {
        var dim = new Border { Background = Pry.App.Services.PryVisualTheme.Get("Canvas") };
        captureBackground?.Invoke(null, dim);
        return new Grid { Background = Pry.App.Services.PryVisualTheme.Get("Canvas"), Children = { dim, content } };
    }
}
