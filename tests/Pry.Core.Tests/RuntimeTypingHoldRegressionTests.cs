using Pry.Core.Runtime;
using Xunit;

namespace Pry.Core.Tests;

/// <summary>
/// A live typing lease must hold input before a Turn is formed. MaxBufferMs and a
/// forced input previously formed repeated turns which ReplyGate immediately deferred.
/// Uses the real Runtime plus existing recording ports and a deterministic timer clock.
/// </summary>
public sealed class RuntimeTypingHoldRegressionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const int TypingTtlMs = 200;
    private const int MaximumBufferMs = 50;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renewed_typing_holds_expired_or_forced_buffer_without_form_defer_churn_and_stop_releases_once(bool forced)
    {
        var h = await CreateAsync();
        await using var runtime = h.Runtime;
        await runtime.NotifyTypingAsync(true, Token);
        await runtime.SubmitUserInputAsync(new("已经发送、仍在编辑下一条"), forced, Token);

        // Keep editing for six times MaxBufferMs. Each report renews the typing lease;
        // timers and explicit stale/duplicate TurnDue callbacks must all remain harmless.
        for (var edit = 0; edit < 10; edit++)
        {
            h.Clock.Advance(TimeSpan.FromMilliseconds(30));
            await runtime.NotifyTypingAsync(true, Token);
            await runtime.AcceptAsync(RuntimeEvent.TurnDue(h.Clock.GetUtcNow()), Token);
            AssertHeld(h);
        }
        Assert.True(h.Clock.GetUtcNow() - DateTimeOffset.UnixEpoch > TimeSpan.FromMilliseconds(MaximumBufferMs));
        for (var due = 0; due < 10; due++)
            await runtime.AcceptAsync(RuntimeEvent.TurnDue(h.Clock.GetUtcNow()), Token);
        AssertHeld(h);

        await runtime.NotifyTypingAsync(false, Token);
        // An already expired buffer may open immediately on stop; a debounce timer is
        // also allowed. Neither path may duplicate or discard the durable input.
        h.Clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.True(await runtime.DrainAsync(TimeSpan.FromSeconds(2), Token));
        AssertReleasedExactlyOnce(h);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await runtime.AcceptAsync(RuntimeEvent.TurnDue(h.Clock.GetUtcNow()), Token);
        AssertReleasedExactlyOnce(h);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lost_typing_stop_expires_at_the_lease_and_the_scheduled_wakeup_releases_once(bool forced)
    {
        var h = await CreateAsync();
        await using var runtime = h.Runtime;
        await runtime.NotifyTypingAsync(true, Token);
        await runtime.SubmitUserInputAsync(new("客户端丢失了停止输入通知"), forced, Token);

        h.Clock.Advance(TimeSpan.FromMilliseconds(MaximumBufferMs + 1));
        AssertHeld(h);
        h.Clock.Advance(TimeSpan.FromMilliseconds(TypingTtlMs - MaximumBufferMs - 2));
        AssertHeld(h); // one millisecond before expiry

        // No stop notification and no manually injected TurnDue: the Runtime's own
        // registered wakeup must release the buffer when the typing lease expires.
        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await runtime.DrainAsync(TimeSpan.FromSeconds(2), Token));
        AssertReleasedExactlyOnce(h);
        Assert.Contains(runtime.TraceEntries, item => item.Event == RuntimeEventKind.TurnDue);
    }

    [Fact]
    public async Task Forced_input_without_typing_still_opens_one_turn_immediately()
    {
        var h = await CreateAsync();
        await using var runtime = h.Runtime;
        await runtime.SubmitUserInputAsync(new("立即发送"), true, Token);
        Assert.True(await runtime.DrainAsync(TimeSpan.FromSeconds(2), Token));
        AssertReleasedExactlyOnce(h);
        Assert.Equal(DateTimeOffset.UnixEpoch, h.Clock.GetUtcNow());
    }

    private static void AssertHeld(Harness h)
    {
        Assert.Equal(0, h.Composer.Calls);
        Assert.Empty(h.Runtime.RecentTurns);
        Assert.Empty(h.Sink.Turns);
        Assert.DoesNotContain(h.Runtime.TraceEntries, item => item.Action is "formed" or "deferred");
        Assert.Equal(1, h.Runtime.Snapshot().PendingInputCount);
        Assert.Equal(1, h.Store.AppendedInputs);
    }

    private static void AssertReleasedExactlyOnce(Harness h)
    {
        Assert.Equal(1, h.Composer.Calls);
        Assert.Single(h.Runtime.RecentTurns);
        Assert.Single(h.Runtime.TraceEntries, item => item.Action == "formed");
        Assert.DoesNotContain(h.Runtime.TraceEntries, item => item.Action == "deferred");
        Assert.DoesNotContain(h.Sink.Turns, item => item.Outcome == RuntimeTurnOutcome.Deferred);
        Assert.Equal(0, h.Runtime.Snapshot().PendingInputCount);
        Assert.Equal(1, h.Store.AppendedInputs);
    }

    private static async Task<Harness> CreateAsync()
    {
        var clock = new ManualClock();
        var store = new FakeRuntimeStore(new RuntimeLedger());
        // A silent model result avoids delivery timers: this regression concerns only
        // when planning is allowed to start, not bubble pacing.
        var composer = new ControlledComposer((_, _, _) => Task.FromResult(ResponsePlan.Nothing("test_silent_result")));
        var sink = new RecordingSink();
        var settings = RuntimeSettingsFactory.Fast(debounceMs: 10, maxBufferMs: MaximumBufferMs) with
        {
            TypingHoldMs = TypingTtlMs
        };
        var runtime = await ConversationRuntime.CreateAsync(new("typing-room", "typing-instance", clock,
            settings, store, composer, ScriptedAdvisor.AlwaysSpeak(), ScriptedClassifier.Heuristic(), sink), Token);
        return new(runtime, clock, store, composer, sink);
    }

    private sealed record Harness(ConversationRuntime Runtime, ManualClock Clock, FakeRuntimeStore Store,
        ControlledComposer Composer, RecordingSink Sink);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private readonly List<ManualTimer> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
        public void Advance(TimeSpan duration)
        {
            _now += duration;
            foreach (var timer in _timers.ToArray()) timer.FireIfDue(_now);
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? _due;
            private TimeSpan _period;
            private bool _disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed) return false;
                _period = period;
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetUtcNow() + dueTime;
                return true;
            }
            public void FireIfDue(DateTimeOffset now)
            {
                if (_disposed || _due is not { } due || due > now) return;
                _due = _period == Timeout.InfiniteTimeSpan ? null : now + _period;
                callback(state);
            }
            public void Dispose() { _disposed = true; _due = null; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
