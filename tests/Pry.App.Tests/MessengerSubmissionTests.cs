using Pry.App.Services;
using Xunit;

namespace Pry.App.Tests;

public sealed class MessengerSubmissionTests
{
    [Fact]
    public async Task Role_busy_allows_new_input_but_an_inflight_receipt_is_not_submitted_twice()
    {
        var state = new MessengerComposerState();
        state.SetReplyBusy(true);
        Assert.True(state.CanSubmit);
        var receipt = new TaskCompletionSource();
        var posts = 0;
        Task Post() { posts++; return receipt.Task; }
        var first = state.SubmitAsync("room", () => Task.CompletedTask, Post);
        Assert.Equal(1, posts);
        state.SetReplyBusy(false); // an Idle SSE event cannot unlock receipt ownership
        Assert.False(state.CanSubmit);
        Assert.False(await state.SubmitAsync("room", () => Task.CompletedTask, Post));
        Assert.Equal(1, posts);
        receipt.SetResult();
        Assert.True(await first);
        state.SetReplyBusy(true);
        Assert.True(state.CanSubmit);
        Assert.True(await state.SubmitAsync("room", () => Task.CompletedTask, () => { posts++; return Task.CompletedTask; }));
        Assert.Equal(2, posts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_receipt_cannot_own_a_draft_edited_while_waiting(bool returnToOriginal)
    {
        var state = new MessengerComposerState();
        state.DraftChanged(userEdit: false); // restored first draft
        var revision = state.DraftRevision;
        var receipt = new TaskCompletionSource();
        var send = state.SubmitAsync("room", () => Task.CompletedTask, () => receipt.Task);
        state.DraftChanged(userEdit: true);
        if (returnToOriginal) state.DraftChanged(userEdit: true);
        receipt.SetResult();
        await send;
        Assert.False(state.IsCurrentDraft(revision));
    }

    [Fact]
    public async Task Attachment_changes_invalidate_the_snapshot_without_claiming_user_typing()
    {
        var state = new MessengerComposerState();
        var revision = state.DraftRevision;
        var receipt = new TaskCompletionSource();
        var send = state.SubmitAsync("room", () => Task.CompletedTask, () => receipt.Task);
        state.DraftChanged(userEdit: false); // uploaded/removed attachments
        Assert.False(state.IsTyping);
        receipt.SetResult();
        await send;
        Assert.False(state.IsCurrentDraft(revision));
    }

    [Fact]
    public async Task Unchanged_draft_remains_owned_by_its_accepted_submission()
    {
        var state = new MessengerComposerState();
        state.DraftChanged(userEdit: true);
        var revision = state.DraftRevision;
        Assert.True(await state.SubmitAsync("room", () => Task.CompletedTask, () => Task.CompletedTask));
        Assert.True(state.IsCurrentDraft(revision));
        Assert.False(state.IsTyping);
    }

    [Fact]
    public async Task Reply_busy_and_programmatic_draft_changes_do_not_start_typing()
    {
        var clock = new Clock();
        var state = new MessengerComposerState(clock);
        state.SetReplyBusy(true);
        state.DraftChanged(userEdit: false);
        Assert.False(state.IsTyping);
        state.DraftChanged(userEdit: true);
        Assert.True(state.IsTyping);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(state.IsTyping);
        state.DraftChanged(userEdit: true);
        await state.SubmitAsync("room", () => Task.CompletedTask, () => Task.CompletedTask);
        state.DraftChanged(userEdit: false); // receipt clears the editor
        Assert.False(state.IsTyping);
    }

    [Fact]
    public async Task Typing_report_barrier_completes_before_the_turn_post()
    {
        var state = new MessengerComposerState();
        state.DraftChanged(userEdit: true);
        var previousReport = new TaskCompletionSource();
        var order = new List<string>();
        var send = state.SubmitAsync("room", async () =>
        {
            await previousReport.Task;
            order.Add(state.IsTyping ? "typing:true" : "typing:false");
        }, () => { order.Add("turn"); return Task.CompletedTask; });
        Assert.Empty(order);
        previousReport.SetResult();
        await send;
        Assert.Equal(["typing:false", "turn"], order);
    }

    [Fact]
    public async Task Activity_updates_during_a_delayed_report_are_coalesced_into_the_latest_state()
    {
        var state = new MessengerComposerState();
        var receipt = new TaskCompletionSource();
        var reported = new List<bool>();
        Task Report()
        {
            reported.Add(state.IsTyping);
            return reported.Count == 1 ? receipt.Task : Task.CompletedTask;
        }
        var first = state.ReportActivityAsync(Report);
        state.DraftChanged(userEdit: true);
        await state.ReportActivityAsync(Report);
        await state.ReportActivityAsync(Report);
        Assert.Equal([false], reported);
        receipt.SetResult();
        await first;
        Assert.Equal([false, true], reported);
    }

    [Fact]
    public async Task Real_activity_queue_is_drained_before_submit_and_remove()
    {
        var state = new MessengerComposerState();
        state.DraftChanged(userEdit: true);
        var receipt = new TaskCompletionSource();
        var order = new List<string>();
        Task Report()
        {
            order.Add(state.IsTyping ? "typing:true" : "typing:false");
            return order.Count == 1 ? receipt.Task : Task.CompletedTask;
        }
        var first = state.ReportActivityAsync(Report);
        var send = state.SubmitAsync("room", () => state.ReportActivityAsync(Report, waitForPrevious: true),
            () => { order.Add("post"); return Task.CompletedTask; });
        Assert.Equal(["typing:true"], order);
        receipt.SetResult();
        await first;
        await send;
        await state.RemoveActivityAsync(() => { order.Add("remove"); return Task.CompletedTask; });
        Assert.Equal("post", order[^2]);
        Assert.Equal("remove", order[^1]);
        Assert.All(order.Skip(1).TakeWhile(x => x != "post"), item => Assert.Equal("typing:false", item));
    }

    [Fact]
    public async Task New_edit_during_submission_is_preserved_as_real_typing()
    {
        var state = new MessengerComposerState();
        var receipt = new TaskCompletionSource();
        var send = state.SubmitAsync("room", () => Task.CompletedTask, () => receipt.Task);
        state.DraftChanged(userEdit: true);
        receipt.SetResult();
        await send;
        Assert.True(state.IsTyping);
    }

    [Fact]
    public async Task Stop_waits_for_pending_post_and_holds_new_submissions_until_cancel_receipt()
    {
        var state = new MessengerComposerState();
        var post = new TaskCompletionSource();
        var cancel = new TaskCompletionSource();
        var order = new List<string>();
        var send = state.SubmitAsync("room", () => Task.CompletedTask,
            () => { order.Add("post"); return post.Task; });
        var stop = state.StopAsync("room", () => { order.Add("cancel"); return cancel.Task; });
        Assert.Equal(["post"], order);
        post.SetResult();
        Assert.Equal(["post", "cancel"], order);
        Assert.False(state.CanSubmit);
        Assert.False(await state.SubmitAsync("room", () => Task.CompletedTask,
            () => throw new InvalidOperationException("must not send while Stop is pending")));
        Assert.False(await state.StopAsync("room", () => throw new InvalidOperationException("duplicate cancel")));
        cancel.SetResult();
        Assert.True(await stop);
        Assert.True(await send);
        Assert.True(state.CanSubmit);
    }

    [Fact]
    public async Task Failed_post_releases_waiting_stop_without_automatically_retrying()
    {
        var state = new MessengerComposerState();
        var post = new TaskCompletionSource();
        var posts = 0;
        var cancels = 0;
        var send = state.SubmitAsync("room", () => Task.CompletedTask, () => { posts++; return post.Task; });
        var stop = state.StopAsync("room", () => { cancels++; return Task.CompletedTask; });
        post.SetException(new IOException("response unknown"));
        await Assert.ThrowsAsync<IOException>(() => send);
        Assert.True(await stop);
        Assert.Equal(1, posts);
        Assert.Equal(1, cancels);
        Assert.True(state.CanSubmit);
    }

    [Fact]
    public async Task Stopping_a_different_room_does_not_wait_for_an_unrelated_submission()
    {
        var state = new MessengerComposerState();
        var post = new TaskCompletionSource();
        var send = state.SubmitAsync("old-room", () => Task.CompletedTask, () => post.Task);
        var cancelled = false;
        Assert.True(await state.StopAsync("new-room", () => { cancelled = true; return Task.CompletedTask; }));
        Assert.True(cancelled);
        Assert.False(state.CanSubmit); // the old room still owns its pending receipt
        post.SetResult();
        await send;
        Assert.True(state.CanSubmit);
    }

    [Fact]
    public void Window_wiring_uses_the_tested_ownership_typing_and_existing_immediate_contract()
    {
        var root = FindRoot();
        var window = File.ReadAllText(Path.Combine(root, "src/Pry.App/PryMessengerWindow.axaml.cs"));
        var companion = File.ReadAllText(Path.Combine(root, "src/Pry.App/PryMessengerWindow.Companion.cs"));
        Assert.Contains("await _composer.SubmitAsync(room,", window);
        Assert.Contains("() => ReportActivityAsync(waitForPrevious: true)", window);
        Assert.Contains("revision == _roomRevision && _composer.IsCurrentDraft(draftRevision)", window);
        Assert.Contains("savedDraft.Revision == draftRevision", window);
        Assert.Contains("await _composer.StopAsync(room, () => _api.CancelTurnAsync(room))", window);
        Assert.Contains("await SendAsync(immediate: immediate)", window);
        Assert.Contains("new SubmitTurnRequest(text, stickerId, immediate,", window);
        Assert.Contains("ComposerTextBox.PropertyChanged", companion);
        Assert.Contains("_composer.DraftChanged(userEdit: !_settingComposerText)", companion);
        Assert.Contains("IsTyping: _composer.IsTyping", companion);
        Assert.Contains("await _composer.ReportActivityAsync(async () =>", companion);
        Assert.DoesNotContain("IsTyping: (DateTimeOffset.UtcNow - _lastActivity)", companion);
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pry.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Pry.slnx");
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 11, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
