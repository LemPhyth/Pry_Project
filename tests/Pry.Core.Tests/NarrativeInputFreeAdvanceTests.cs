using Microsoft.Data.Sqlite;
using Pry.Core.Narrative;
using Pry.Core.Narrative.Storage;
using Xunit;

namespace Pry.Core.Tests;

public sealed class NarrativeInputFreeAdvanceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(NarrativeTriggerKind.IntentDue)]
    [InlineData(NarrativeTriggerKind.SceneAdvance)]
    public async Task Consecutive_input_free_events_advance_story_without_reconsuming_inputs_and_survive_reopen(NarrativeTriggerKind trigger)
    {
        await using var fixture = await Fixture.CreateAsync();
        for (var story = 1; story <= 2; story++)
        {
            var request = fixture.Request(story, trigger);
            var commit = fixture.Commit(request, "due-" + story);
            var result = await fixture.Store.TryCommitAtomicAsync(request, commit, cancellationToken: Token);
            Assert.True(result.Accepted, result.Detail);
            Assert.Empty(result.Applied!.ConsumedInputSeqs);
            Assert.Empty(result.Applied.PerceivedInputRefs.Refs);
            Assert.Equal(7, result.State!.ProcessedThrough.Seq);
            Assert.Equal(story + 1, result.State.StoryVersion);
        }
        await fixture.ReopenAsync();
        await fixture.AssertUnchangedAsync(entries: 3, story: 3);
        Assert.Equal(2, await fixture.CountAsync("SELECT count(*) FROM narrative_input_receipts WHERE commit_id LIKE 'due-%' AND consumed_input_seqs='' AND processed_through_seq=7"));
        Assert.Equal(0, await fixture.CountAsync("SELECT count(*) FROM narrative_outbox"));
    }

    [Fact]
    public async Task An_input_free_commit_cannot_be_replayed_or_replaced_by_a_stale_story_snapshot()
    {
        await using var fixture = await Fixture.CreateAsync();
        var request = fixture.Request(1);
        var commit = fixture.Commit(request, "due-once");
        Assert.True((await fixture.Store.TryCommitAtomicAsync(request, commit, cancellationToken: Token)).Accepted);
        var replay = await fixture.Store.TryCommitAtomicAsync(request, commit, cancellationToken: Token);
        Assert.False(replay.Accepted);
        Assert.Equal(NarrativeContractReason.CommitAlreadyApplied, replay.Reason);
        var stale = await fixture.Store.TryCommitAtomicAsync(request, fixture.Commit(request, "late-due"), cancellationToken: Token);
        Assert.False(stale.Accepted);
        Assert.Equal(NarrativeContractReason.LateCommitRejected, stale.Reason);
        await fixture.ReopenAsync();
        await fixture.AssertUnchangedAsync(entries: 2, story: 2);
    }

    [Theory]
    [InlineData(6, NarrativeContractReason.WatermarkNotAdvancing)]
    [InlineData(8, NarrativeContractReason.ProcessedBeyondBatch)]
    public async Task An_input_free_commit_cannot_move_the_input_cursor_in_either_direction(long claimedWatermark, NarrativeContractReason expected)
    {
        await using var fixture = await Fixture.CreateAsync();
        var request = fixture.Request(1);
        var commit = fixture.Commit(request, "bad-watermark") with { ProcessedThrough = new ProcessedThroughSeq(claimedWatermark) };
        var result = await fixture.Store.TryCommitAtomicAsync(request, commit, cancellationToken: Token);
        Assert.False(result.Accepted);
        Assert.Equal(expected, result.Reason);
        await fixture.ReopenAsync();
        await fixture.AssertUnchangedAsync(entries: 1, story: 1);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public async Task A_changed_issuance_baseline_cannot_claim_the_current_cursor_without_a_matching_snapshot(long issuanceBaseline)
    {
        await using var fixture = await Fixture.CreateAsync();
        var request = fixture.Request(1) with { ProcessedThroughAtIssue = new ProcessedThroughSeq(issuanceBaseline) };
        var commit = fixture.Commit(request, "bad-baseline") with { ProcessedThrough = new ProcessedThroughSeq(7) };
        var result = await fixture.Store.TryCommitAtomicAsync(request, commit, cancellationToken: Token);
        Assert.False(result.Accepted);
        Assert.Equal(NarrativeContractReason.WatermarkNotAdvancing, result.Reason);
        await fixture.AssertUnchangedAsync(entries: 1, story: 1);
    }

    [Theory]
    [InlineData(true, NarrativeContractReason.ProcessedInputUnreceived)]
    [InlineData(false, NarrativeContractReason.PerceivedInputUnknown)]
    public async Task Historical_input_cannot_be_reintroduced_as_consumed_or_perceived_by_an_input_free_event(bool consumed, NarrativeContractReason expected)
    {
        await using var fixture = await Fixture.CreateAsync();
        var request = fixture.Request(1);
        var commit = fixture.Commit(request, "forged-input") with
        {
            ConsumedInputSeqs = consumed ? [7] : [],
            PerceivedInputRefs = consumed ? PerceivedInputRefs.None : new PerceivedInputRefs { Refs = [new InputRef(7, "real-input-7", "room")] },
        };
        var result = await fixture.Store.TryCommitAtomicAsync(request, commit, cancellationToken: Token);
        Assert.False(result.Accepted);
        Assert.Equal(expected, result.Reason);
        await fixture.AssertUnchangedAsync(entries: 1, story: 1);
    }

    [Theory]
    [InlineData(NarrativeTriggerKind.UserInput, false)]
    [InlineData(NarrativeTriggerKind.UserInput, true)]
    [InlineData((NarrativeTriggerKind)999, false)]
    public async Task User_or_unknown_events_cannot_borrow_the_input_free_advance_exemption(NarrativeTriggerKind trigger, bool carriesInput)
    {
        await using var fixture = await Fixture.CreateAsync();
        var request = fixture.Request(1, trigger) with
        {
            Inputs = carriesInput ? [new InputRef(8, "real-input-8", "room")] : [],
            RequiresInput = carriesInput,
        };
        var result = await fixture.Store.TryCommitAtomicAsync(request, fixture.Commit(request, "not-an-advance"), cancellationToken: Token);
        Assert.False(result.Accepted);
        Assert.Equal(NarrativeContractReason.WatermarkNotAdvancing, result.Reason);
        await fixture.AssertUnchangedAsync(entries: 1, story: 1);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private static readonly CharacterInstanceId Instance = CharacterInstanceId.Create("input-free-instance");
        private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-input-free-" + Guid.NewGuid().ToString("N"));
        private string PathToDatabase => Path.Combine(_root, "narrative.db");
        public NarrativeSqliteStore Store { get; private set; } = null!;
        private long _epoch;

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            try
            {
                await fixture.ReopenAsync();
                var registered = await fixture.Store.RegisterInstanceAsync(new CharacterInstanceKey
                    { LocalUserId = "local", CharacterId = "character" }, Instance, InstanceProvenance.HostBound, cancellationToken: Token);
                Assert.True(registered.Accepted);
                var ownership = await fixture.Store.AcquireWriteOwnershipAsync(Instance, EngineMode.NarrativeV1, "host", Now, Token);
                Assert.True(ownership.Accepted);
                fixture._epoch = ownership.Ticket!.OwnershipEpoch;
                var input = fixture.Request(0, NarrativeTriggerKind.UserInput) with
                {
                    Inputs = [new InputRef(7, "real-input-7", "room")], RequiresInput = true,
                    ProcessedThroughAtIssue = new ProcessedThroughSeq(6),
                };
                var seed = fixture.Commit(input, "seed-input") with
                {
                    ProcessedThrough = new ProcessedThroughSeq(7), ConsumedInputSeqs = [7],
                    PerceivedInputRefs = new PerceivedInputRefs { Refs = input.Inputs },
                };
                var result = await fixture.Store.TryCommitAtomicAsync(input, seed, cancellationToken: Token);
                Assert.True(result.Accepted, result.Detail);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        public NarrativeRequest Request(long story, NarrativeTriggerKind trigger = NarrativeTriggerKind.IntentDue) => new()
        {
            InstanceId = Instance, ConversationId = "room", BatchId = "batch-" + story, Inputs = [], RequiresInput = false,
            Trigger = trigger, StoryVersion = story, ProcessedThroughAtIssue = new ProcessedThroughSeq(7),
            OwnershipEpoch = _epoch, IssuedByWriter = "host", IssuedAtUtc = Now.AddMinutes(story),
        };

        public NarrativeCommit Commit(NarrativeRequest request, string id) => new()
        {
            CommitId = id, InstanceId = request.InstanceId, ConversationId = request.ConversationId, BatchId = request.BatchId,
            NarrativeProse = "她继续整理画具。", ProcessedThrough = request.ProcessedThroughAtIssue,
            PerceivedInputRefs = PerceivedInputRefs.None, ExpectedStoryVersion = request.StoryVersion,
            OwnershipEpoch = _epoch, CommittedByWriter = "host", CommittedAtUtc = request.IssuedAtUtc,
            ProposalId = "proposal-" + id, ContentHash = "sha256:" + id,
            Actions = [new CommunicationAction { ActionId = "silence-" + id, TargetConversationId = "room", Mode = CommunicationMode.Silence }],
        };

        public async Task ReopenAsync()
        {
            Store?.Dispose();
            Store = new NarrativeSqliteStore(PathToDatabase);
            await Store.InitializeAsync(Token);
        }

        public async Task AssertUnchangedAsync(int entries, int story)
        {
            var state = Assert.IsType<NarrativeInstanceState>(await Store.StateOfAsync(Instance, Token));
            Assert.Equal(7, state.ProcessedThrough.Seq);
            Assert.Equal(story, state.StoryVersion);
            Assert.Equal(entries, state.AppliedCommitCount);
            Assert.Equal(entries, await CountAsync("SELECT count(*) FROM narrative_entries"));
            Assert.Equal(entries, await CountAsync("SELECT count(*) FROM narrative_input_receipts"));
        }

        public async Task<long> CountAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={PathToDatabase};Pooling=False");
            await connection.OpenAsync(Token);
            await using var command = connection.CreateCommand(); command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync(Token));
        }

        public ValueTask DisposeAsync()
        {
            Store?.Dispose();
            SqliteTestPools.Clear(PathToDatabase);
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            return ValueTask.CompletedTask;
        }
    }
}
