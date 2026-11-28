using System.Text.Json;
using Pry.App.Services;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

public sealed class MessengerOutcomeStatusTests
{
    [Theory]
    [InlineData("DoNothing", "narrator_silent", "暂不回应", false)]
    [InlineData("Interrupted", "client_cancelled", "已停止", false)]
    [InlineData("Interrupted", "user_started_typing", "等待你继续输入", true)]
    [InlineData("Failed", "provider_auth", "失败", false)]
    [InlineData("FencedOut", "epoch_changed", "已失效", false)]
    [InlineData("Deferred", "user_typing", "等待继续评估", true)]
    [InlineData("PartiallyDelivered", "interrupted", "已发送的内容保留", false)]
    public async Task Outcomes_are_status_only_and_idle_or_history_refresh_cannot_erase_them(string outcome, string reason, string expected, bool waiting)
    {
        var surface = new Surface();
        var controller = new MessengerEventStreamController("room", 1, () => 1, surface);
        await controller.HandleEventAsync(Event("turn.outcome", new { turnId = 1, currentTurnId = (long?)null, outcome, reason }));
        Assert.Contains(expected, surface.Text);
        Assert.Equal(waiting, surface.Sending);
        Assert.Equal(0, surface.HistoryReads);
        var terminal = surface.Text;
        await controller.HandleEventAsync(Event("turn.state", new { state = "Idle" }));
        Assert.Equal(terminal, surface.Text);
        await controller.HandleEventAsync(Event("message.created", new { }));
        Assert.Equal(terminal, surface.Text);
        await controller.HandleEventAsync(Event("turn.state", new { state = "ModelThinking" }));
        Assert.Equal("Pry 正在思考…", surface.Text);
    }

    [Fact]
    public async Task An_old_outcome_and_its_legacy_completion_do_not_stop_a_new_active_turn()
    {
        var surface = new Surface();
        var controller = new MessengerEventStreamController("room", 1, () => 1, surface);
        await controller.HandleEventAsync(Event("turn.state", new { state = "ModelThinking" }));
        await controller.HandleEventAsync(Event("turn.outcome", new { turnId = 1, currentTurnId = 2, outcome = "Interrupted", reason = "replaced" }));
        await controller.HandleEventAsync(Event("turn.completed", new { turnId = 1 }));
        Assert.True(surface.Sending);
        Assert.Equal("Pry 正在思考…", surface.Text);
        await controller.HandleEventAsync(Event("turn.outcome", new { turnId = 2, currentTurnId = (int?)null, outcome = "DoNothing", reason = "narrator_silent" }));
        Assert.Contains("暂不回应", surface.Text);
    }

    [Fact]
    public async Task Reused_turn_ids_after_a_new_runtime_cycle_are_not_filtered_forever()
    {
        var surface = new Surface();
        var controller = new MessengerEventStreamController("room", 1, () => 1, surface);
        await controller.HandleEventAsync(Event("turn.outcome", new { turnId = 99, outcome = "Completed" }));
        await controller.HandleEventAsync(Event("turn.state", new { state = "UserPending" }));
        Assert.Equal("正在等待处理你的输入…", surface.Text);
        Assert.DoesNotContain("已送达", surface.Text);
        await controller.HandleEventAsync(Event("turn.outcome", new { turnId = 1, outcome = "DoNothing" }));
        Assert.Contains("暂不回应", surface.Text);
    }

    [Fact]
    public async Task Malformed_or_future_outcomes_do_not_invent_a_status_or_history_message()
    {
        var surface = new Surface();
        var controller = new MessengerEventStreamController("room", 1, () => 1, surface);
        await controller.HandleEventAsync(Event("turn.outcome", new { outcome = 42, reason = true }));
        await controller.HandleEventAsync(Event("turn.outcome", new { outcome = "future_outcome" }));
        await controller.HandleEventAsync(Event("turn.state", new[] { "Idle" }));
        Assert.Equal("可以开始对话", surface.Text);
        Assert.Equal(0, surface.HistoryReads);
    }

    [Fact]
    public async Task A_previous_rooms_terminal_event_cannot_change_the_current_room()
    {
        var surface = new Surface();
        await new MessengerEventStreamController("room", 1, () => 2, surface)
            .HandleEventAsync(Event("turn.outcome", new { outcome = "Failed" }));
        Assert.Equal("可以开始对话", surface.Text);
        Assert.False(surface.Sending);
    }

    private static ConversationEvent Event(string type, object data) => new(1, type, DateTimeOffset.UnixEpoch,
        JsonSerializer.SerializeToElement(data));
    private sealed class Surface : IMessengerStreamSurface
    {
        private readonly MessengerTurnStatus _status = new();
        public string Text { get; private set; } = "可以开始对话";
        public bool Sending { get; private set; }
        public int HistoryReads { get; private set; }
        public Task RefreshHistoryAsync(string roomId, long revision) { HistoryReads++; Text = _status.History(Sending); return Task.CompletedTask; }
        public Task RefreshRoomsAsync() => Task.CompletedTask;
        public void SetSending(bool sending) => Sending = sending;
        public void SetStatusText(string text) => Text = text;
        public void ShowTurnOutcome(string text) { _status.Outcome(text); Text = text; }
        public void ShowTurnState(string? state) { Sending = state is not null && state != "Idle"; Text = _status.Phase(state); }
    }
}
