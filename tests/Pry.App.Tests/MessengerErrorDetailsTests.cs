using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

public sealed class MessengerErrorDetailsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_has_reachable_details_and_survives_outcome_idle_and_history_in_both_event_orders(bool outcomeFirst)
    {
        var surface = new Surface(); var controller = Controller(surface);
        var failure = Event("turn.failed", new { conversationId = "room", turnId = 2, generationId = 1,
            currentTurnId = (int?)null, code = "provider_auth", message = "safe diagnostic", traceId = "trace-f", retryable = false });
        var outcome = Event("turn.outcome", new { turnId = 2, generationId = 1, outcome = "Failed", reason = "provider_auth" });
        if (outcomeFirst) await controller.HandleEventAsync(outcome);
        await controller.HandleEventAsync(failure);
        if (!outcomeFirst) await controller.HandleEventAsync(outcome);
        var error = Assert.IsType<PryUserError>(surface.Status.LastError);
        Assert.Contains("API Key", error.Body);
        Assert.Contains("trace-f", error.TechnicalDetail);
        Assert.DoesNotContain("safe diagnostic", surface.Text);
        await controller.HandleEventAsync(Event("turn.state", new { state = "Idle" }));
        await controller.HandleEventAsync(Event("message.created", new { }));
        Assert.Same(error, surface.Status.LastError);
        Assert.Equal(error.Body, surface.Text);
        var notice = NoticeContentFactory.Create(error);
        Assert.False(notice.Technical.IsVisible);
        notice.Toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(notice.Technical.IsVisible);
        Assert.Contains("trace-f", notice.Technical.Text);
        Assert.IsType<SelectableTextBlock>(notice.Technical);
        await controller.HandleEventAsync(Event("turn.state", new { state = "UserPending" }));
        Assert.Null(surface.Status.LastError);
        Assert.DoesNotContain("已送达", surface.Text);
    }

    [Fact]
    public async Task Old_turns_generations_foreign_rooms_and_a_stale_subscription_cannot_replace_the_current_error()
    {
        var surface = new Surface(); var controller = Controller(surface);
        await controller.HandleEventAsync(Event("turn.failed", new { conversationId = "room", turnId = 5, generationId = 2, code = "context_overflow", traceId = "current" }));
        var current = surface.Status.LastError;
        await controller.HandleEventAsync(Event("turn.failed", new { conversationId = "room", turnId = 4, generationId = 3, currentTurnId = 5, code = "provider_auth" }));
        await controller.HandleEventAsync(Event("turn.failed", new { conversationId = "room", turnId = 5, generationId = 1, code = "provider_auth" }));
        await controller.HandleEventAsync(Event("turn.failed", new { conversationId = "other-room", turnId = 8, generationId = 1, code = "provider_auth" }));
        await new MessengerEventStreamController("room", 1, () => 2, surface).HandleEventAsync(Event("turn.failed", new { code = "provider_auth" }));
        Assert.Same(current, surface.Status.LastError);
        Assert.Contains("上下文", surface.Text);
        Assert.Equal(0, surface.HistoryReads);
    }

    [Fact]
    public async Task Outcome_only_and_malformed_legacy_failures_still_have_safe_details_without_chat_bubbles()
    {
        var surface = new Surface(); var controller = Controller(surface);
        await controller.HandleEventAsync(Event("turn.outcome", new { turnId = 1, outcome = "Failed", reason = "context_overflow" }));
        Assert.Contains("上下文", surface.Status.LastError!.Body);
        await controller.HandleEventAsync(Event("turn.failed", new { code = 42, message = new[] { "raw" }, retryable = "yes" }));
        Assert.NotNull(surface.Status.LastError);
        Assert.Contains("不会自动重新生成", surface.Status.LastError.Body);
        Assert.DoesNotContain("raw", surface.Text);
        Assert.Equal(0, surface.HistoryReads);
    }

    [Fact]
    public void Stream_termination_keeps_its_protocol_diagnostic_reachable_and_reset_clears_it()
    {
        var surface = new Surface();
        Controller(surface).HandleFaulted(new PryBackendException((HttpStatusCode)426,
            PryProtocol.MismatchErrorCode, "safe protocol diagnostic", "trace-stream", false));
        Assert.Contains("已停止重连", surface.Text);
        Assert.Contains("trace-stream", surface.Status.LastError!.TechnicalDetail);
        surface.Status.Reset();
        Assert.Null(surface.Status.LastError);
    }

    [Fact]
    public void Window_has_a_real_error_action_and_checks_the_room_again_after_UI_dispatch()
    {
        var root = Root();
        var xaml = File.ReadAllText(Path.Combine(root, "src/Pry.App/PryMessengerWindow.axaml"));
        var source = File.ReadAllText(Path.Combine(root, "src/Pry.App/PryMessengerWindow.axaml.cs"));
        Assert.Contains("x:Name=\"TurnErrorButton\"", xaml);
        Assert.Contains("Click=\"TurnError_Click\"", xaml);
        Assert.Contains("await ShowNoticeAsync(error.Headline, error)", source);
        Assert.Contains("if (_conversationId != roomId || _roomRevision != revision) return;", source);
        Assert.Contains("NoticeContentFactory.Create(error).Content", source);
    }

    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pry.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Pry.slnx");
    }
    private static MessengerEventStreamController Controller(Surface surface) => new("room", 1, () => 1, surface);
    private static ConversationEvent Event(string type, object data) => new(1, type, DateTimeOffset.UnixEpoch, JsonSerializer.SerializeToElement(data));
    private sealed class Surface : IMessengerStreamSurface
    {
        public MessengerTurnStatus Status = new();
        public string Text = "";
        public int HistoryReads;
        public bool Sending;
        public Task RefreshHistoryAsync(string roomId, long revision) { HistoryReads++; Text = Status.History(Sending); return Task.CompletedTask; }
        public Task RefreshRoomsAsync() => Task.CompletedTask;
        public void SetSending(bool sending) => Sending = sending;
        public void SetStatusText(string text) => Text = text;
        public void ShowTurnState(string? state) => Text = Status.Phase(state);
        public void ShowTurnOutcome(string text) { Status.Outcome(text); Text = text; }
        public void ShowTurnError(PryUserError error, string roomId, long revision, bool fallback = false) { Status.Error(error, fallback); Text = Status.History(Sending); }
        public void ShowStreamError(PryUserError error, string roomId, long revision) { Status.Error(error); Text = Status.History(Sending); }
    }
}
