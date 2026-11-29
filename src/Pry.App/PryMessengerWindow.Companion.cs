using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Pry.App.Services;
using Pry.Contracts;
using Pry.Core.Models;

namespace Pry.App;

public sealed partial class PryMessengerWindow
{
    private long _backgroundRevision, _messageLoadRevision;
    private IReadOnlyList<ChatMessage> _visibleMessages = [];
    private readonly DispatcherTimer _companionTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly string _activityClientId = Guid.NewGuid().ToString("N");
    private long _activitySequence;
    private DateTimeOffset _lastActivity = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastActivityReportUtc = DateTimeOffset.MinValue;
    private bool _lastReportedTyping;
    private bool _settingComposerText;
    private CancellationTokenSource? _gesture;
    private Control? _gestureAnchor;
    private Flyout? _interactionFlyout;
    private bool _interactionBusy, _companionPolling, _markingRead, _updatingTimeline;
    private string? _retryInteractionKey, _retryInteractionAction, _retryInteractionRoom;
    private readonly Dictionary<string, long> _acknowledgedRead = new();

    private void InitializeCompanionExperience()
    {
        _composer.Changed = UpdateComposerAvailability;
        AddHandler(PointerPressedEvent, (_, _) => RecordActivity(), RoutingStrategies.Tunnel, true);
        AddHandler(KeyDownEvent, (_, _) => RecordActivity(), RoutingStrategies.Tunnel, true);
        // PropertyChanged is synchronous: a delayed TextChanged notification cannot
        // mistake clearing/restoring a draft for the user starting to type.
        ComposerTextBox.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty) return;
            _composer.DraftChanged(userEdit: !_settingComposerText);
            if (_settingComposerText) return;
            RecordActivity();
        };
        MessageScroll.ScrollChanged += (_, _) =>
        {
            if (!IsAtMessageBottom()) return;
            NewMessagesButton.IsVisible = false;
            _ = MarkVisibleReadAsync();
        };
        Activated += (_, _) => { _ = MarkVisibleReadAsync(); };
        SizeChanged += (_, _) => UpdateHistoryLayout();
        _companionTimer.Tick += async (_, _) =>
        {
            if (_companionPolling) return;
            _companionPolling = true;
            try { await ReportActivityAsync(); await RefreshRoomsWithoutSwitchAsync(); }
            catch { HeaderConnectionText.Text = "· 状态同步暂不可用，稍后自动重试"; }
            finally { _companionPolling = false; }
        };
        InteractionButton.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Space)) return;
            e.Handled = true; CancelInteractionGesture(); await OpenInteractionAsync();
        }, RoutingStrategies.Tunnel);
    }

    private void StartCompanionExperience() { _companionTimer.Start(); _ = ReportActivityAsync(); }
    private async Task StopCompanionExperienceAsync()
    {
        _companionTimer.Stop(); CancelInteractionGesture();
        try { await RemoveActivityAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch (TimeoutException) { }
    }
    private async Task RemoveActivityAsync()
    {
        try { await _composer.RemoveActivityAsync(() => _api.RemoveCompanionActivityAsync(_activityClientId)); } catch { }
    }
    private void RecordActivity()
    {
        var now = DateTimeOffset.UtcNow;
        _lastActivity = now;
        var typing = _composer.IsTyping;
        if (typing == _lastReportedTyping && now - _lastActivityReportUtc < TimeSpan.FromSeconds(2.5))
            return;
        _lastReportedTyping = typing;
        _lastActivityReportUtc = now;
        _ = ReportActivityAsync();
    }
    private void SetComposerText(string text)
    {
        _settingComposerText = true;
        try { ComposerTextBox.Text = text; }
        finally { _settingComposerText = false; }
    }
    private async Task ReportActivityAsync(bool waitForPrevious = false)
    {
        if (_preferences is null || _allowClose) return;
        try
        {
            await _composer.ReportActivityAsync(async () =>
            {
                if (_allowClose) return;
                await _api.ReportCompanionActivityAsync(_activityClientId, new ReportCompanionActivityRequest(
                    ++_activitySequence, _conversationId,
                    (int)Math.Clamp((DateTimeOffset.UtcNow - _lastActivity).TotalSeconds, 0, 86400),
                    IsTyping: _composer.IsTyping,
                    IsRecording: _waveInput is not null, IsTranscribing: _speechBusy,
                    IsInteractionOpen: _interactionFlyout?.IsOpen == true || WorkspacePage.IsVisible || CompanionDrawer.IsVisible));
            }, waitForPrevious);
        }
        catch { }
    }

    private bool IsAtMessageBottom() => MessageScroll.Extent.Height - MessageScroll.Viewport.Height - MessageScroll.Offset.Y < 28;
    private async Task MarkVisibleReadAsync()
    {
        if (_updatingTimeline || _markingRead || !IsActive || !IsVisible || WorkspacePage.IsVisible ||
            (Bounds.Width < 900 && !_sidebarCollapsed) || !IsAtMessageBottom() || _conversationId is not { } room) return;
        var through = _visibleMessages.LastOrDefault()?.Id ?? 0;
        if (through <= _acknowledgedRead.GetValueOrDefault(room)) return;
        _markingRead = true;
        try
        {
            var result = await _api.MarkConversationReadAsync(room, through);
            _acknowledgedRead[room] = Math.Max(_acknowledgedRead.GetValueOrDefault(room), result.LastReadMessageId);
            await RefreshRoomsWithoutSwitchAsync();
        }
        catch { }
        finally { _markingRead = false; }
    }
    private void NewMessages_Click(object? sender, RoutedEventArgs e)
    { MessageScroll.ScrollToEnd(); NewMessagesButton.IsVisible = false; _ = MarkVisibleReadAsync(); }

    private void UpdateHistoryLayout()
    {
        var narrow = Bounds.Width > 0 && Bounds.Width < 900;
        ConversationColumnHost.IsVisible = !_sidebarCollapsed;
        ConversationSurface.Width = narrow ? Math.Min(300, Math.Max(240, Bounds.Width - 100)) : _sidebarWidth;
        HistoryBackdrop.IsVisible = narrow && !_sidebarCollapsed;
        HistoryButton.Classes.Set("active", !_sidebarCollapsed);
        KeyboardNavigation.SetTabNavigation(ConversationSurface, !_sidebarCollapsed ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Continue);
    }
    private void CancelInteractionGesture()
    { _gesture?.Cancel(); _gesture?.Dispose(); _gesture = null; _gestureAnchor = null; _interactionFlyout?.Hide(); }

    private async void Interaction_Click(object? sender, RoutedEventArgs e)
    {
        if (_interactionBusy) return;
        CancelInteractionGesture();
        await OpenInteractionAsync(InteractionButton);
    }

    private async void AvatarInteraction_Click(object? sender, RoutedEventArgs e)
    {
        if (_interactionBusy || sender is not Control anchor) return;
        CancelInteractionGesture();
        await OpenInteractionAsync(anchor);
    }

    private async Task HandleMessageBubbleAvatarInteractionAsync(Control bubbleAvatar, bool isDoubleTap = false)
    {
        if (_interactionBusy) return;
        if (isDoubleTap || (_gesture is not null && ReferenceEquals(_gestureAnchor, bubbleAvatar)))
        {
            CancelInteractionGesture();
            UiMotion.AnimatePokeBounce(bubbleAvatar);
            await ExecuteInteractionAsync("poke");
            return;
        }
        CancelInteractionGesture();
        _gestureAnchor = bubbleAvatar;
        var gesture = _gesture = new CancellationTokenSource();
        try
        {
            await Task.Delay(PlatformSettings?.GetDoubleTapTime(PointerType.Mouse) ?? TimeSpan.FromMilliseconds(320), gesture.Token);
            if (_gesture != gesture) return;
            _gesture = null;
            _gestureAnchor = null;
            await OpenInteractionAsync(bubbleAvatar);
        }
        catch (OperationCanceledException) { }
        finally { gesture.Dispose(); }
    }

    private async Task OpenInteractionAsync(Control? anchor = null)
    {
        if (_character is null || _conversationId is null) return;
        var target = anchor ?? InteractionButton;
        var room = _conversationId; var character = _character.Id;
        var panel = new StackPanel { Spacing = 8, Width = 276, Margin = new Thickness(6) };
        var flyout = _interactionFlyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
        panel.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true; flyout.Hide();
        }, RoutingStrategies.Tunnel);
        panel.Children.Add(PryUi.Hint("正在读取角色动作…"));
        flyout.ShowAt(target);
        flyout.Closed += (_, _) => { if (target.Focusable) target.Focus(); _ = ReportActivityAsync(); };
        await ReportActivityAsync();
        try
        {
            var profile = await _api.GetInteractionProfileAsync(character);
            if (room != _conversationId || character != _character?.Id || !flyout.IsOpen) return;
            panel.Children.Clear();
            panel.Children.Add(PryUi.SubHeading($"{_character?.Name ?? "角色"} · 互动"));
            panel.Children.Add(PryUi.Hint("选一个动作，回应此刻的陪伴。"));
            void Action(string id, string label)
            {
                var button = new Button
                {
                    Content = label,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    CornerRadius = new CornerRadius(10)
                };
                button.Click += async (_, _) =>
                {
                    flyout.Hide();
                    UiMotion.AnimatePokeBounce(CharacterAvatar);
                    await ExecuteInteractionAsync(id);
                };
                panel.Children.Add(button);
            }
            Action("poke", "戳一戳");
            foreach (var action in profile.Actions.Where(x => x.Enabled)) Action(action.Id, action.DisplayName);
            panel.Children.Add(PryUi.Divider());
            var settings = new Button { Content = "主动话题设置", Classes = { "ghost" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            settings.Click += (_, _) => { flyout.Hide(); ShowWorkspacePage("主动话题", new ProactiveSettingsPanel(_api, character, room, _replyEngine == "narrator")); };
            panel.Children.Add(settings);
            if (_replyEngine == "narrator")
            {
                var plans = new Button { Content = "查看／取消本房间续聊计划", Classes = { "ghost" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                plans.Click += (_, _) =>
                {
                    if (_conversationId != room || _replyEngine != "narrator") return;
                    flyout.Hide();
                    var pending = new NarrativeFollowupPanel(_api, room);
                    pending.OpenContactSettings += () => ShowWorkspacePage("主动话题", new ProactiveSettingsPanel(_api, character, room, narrator: true));
                    ShowWorkspacePage("稍后续聊计划", pending);
                };
                panel.Children.Add(plans);
            }
            panel.Children.OfType<Button>().FirstOrDefault()?.Focus();
        }
        catch (Exception ex) { panel.Children.Clear(); panel.Children.Add(new TextBlock { Text = $"动作读取失败 · {NoticeContentFactory.StatusText(ex)}", TextWrapping = Avalonia.Media.TextWrapping.Wrap }); }
    }
    private async Task ExecuteInteractionAsync(string action)
    {
        if (_interactionBusy || _conversationId is not { } room) return;
        var revision = _roomRevision;
        var key = _retryInteractionRoom == room && _retryInteractionAction == action && _retryInteractionKey is { } retry ? retry : Guid.NewGuid().ToString("N");
        _interactionBusy = true; InteractionButton.IsEnabled = false;
        ConversationStatusText.Text = "正在与角色互动…";
        try
        {
            var response = await _api.ExecuteInteractionAsync(room, new ExecuteInteractionRequest(action, key));
            _retryInteractionKey = null;
            if (revision != _roomRevision) return;
            ConversationStatusText.Text = response.Replayed ? "互动结果已恢复" : "角色已收到你的互动";
            await ReloadMessagesAsync(room, revision, true); await RefreshRoomsWithoutSwitchAsync();
        }
        catch (Exception ex)
        {
            _retryInteractionRoom = room; _retryInteractionAction = action; _retryInteractionKey = key;
            if (revision == _roomRevision) ConversationStatusText.Text = $"互动未完成 · {NoticeContentFactory.StatusText(ex)}；再次点击可重试。";
        }
        finally { _interactionBusy = false; InteractionButton.IsEnabled = true; }
    }
}
