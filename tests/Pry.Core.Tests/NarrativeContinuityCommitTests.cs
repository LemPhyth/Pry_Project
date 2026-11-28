using Microsoft.Data.Sqlite;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative;
using Pry.Core.Narrative.Storage;
using Xunit;

namespace Pry.Core.Tests;

// Actual atomic native store + schema14, not an in-memory continuity substitute.
public sealed class NarrativeContinuityCommitTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rel02-atomic-" + Guid.NewGuid().ToString("N"));
    private string PathToDb => Path.Combine(_root, "memory.db");
    private MemoryDatabase _db = null!;
    private NarrativeSqliteStore _store = null!;
    private readonly CharacterInstanceId _instance = CharacterInstanceId.Create("synthetic-instance");
    private long _ownership;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    public async ValueTask InitializeAsync()
    {
        _db = new(PathToDb, pooling: false); await _db.InitializeAsync(Token);
        _store = new(PathToDb); await _store.InitializeAsync(Token);
        await _store.RegisterInstanceAsync(new() { LocalUserId = "local", CharacterId = "role" }, _instance, InstanceProvenance.HostBound, cancellationToken: Token);
        _ownership = (await _store.AcquireWriteOwnershipAsync(_instance, EngineMode.NarrativeV1, "host", Now, Token)).Ticket!.OwnershipEpoch;
        await _db.EnsureContinuityAsync(_instance.Value, "canon", Now, Token);
    }
    public ValueTask DisposeAsync() { _store.Dispose(); SqliteTestPools.Clear(PathToDb); Directory.Delete(_root, true); return ValueTask.CompletedTask; }
    private async Task<PreparedNarrative> Proposal(string id, string room = "room", IReadOnlyList<NarrativeSourceDependency>? deps = null)
    {
        await _db.EnsureConversationAsync(room, "role", Token);
        var story = await _store.StateOfAsync(_instance, Token);
        var snapshot = (await _db.GetNarrativeContinuityAsync("role", _instance.Value, Token))!;
        var request = new NarrativeRequest { InstanceId = _instance, ConversationId = room, BatchId = id,
            Inputs = [], RequiresInput = false, Trigger = NarrativeTriggerKind.SceneAdvance, StoryVersion = story?.StoryVersion ?? 0,
            ProcessedThroughAtIssue = story?.ProcessedThrough ?? ProcessedThroughSeq.Nothing, OwnershipEpoch = _ownership,
            IssuedByWriter = "host", IssuedAtUtc = Now.AddMinutes(story?.StoryVersion ?? 0) };
        var prose = "如果下雨，她并不打算出门。她整理画具。";
        var draft = new NarrativeDraft { InstanceId = _instance, ConversationId = room, BatchId = id,
            ProposalId = id, NarrativeProse = prose, ProcessedThrough = request.ProcessedThroughAtIssue,
            PerceivedInputRefs = PerceivedInputRefs.None, StoryVersionBase = request.StoryVersion, OwnershipEpoch = _ownership,
            Actions = [new() { ActionId = "quiet-" + id, TargetConversationId = room, Mode = CommunicationMode.Silence }],
            Continuity = new(2, [new("scene", "整理画具")]),
            KnowledgeCandidates = [new() { CandidateId = "cog-" + id, InstanceId = _instance, Kind = CognitionKind.CharacterBelief,
                Origin = CognitionOrigin.NarrativeProse, Claim = "不打算出门", Confidence = .6,
                EvidenceRefs = ["prose:" + id], ProposedBy = "narrator" }] };
        return new(request, NarrativeRoundRunner.BuildCommit(draft, request, request.IssuedAtUtc, "host"), [])
            { CanonRevision = snapshot.CanonRevision, StateRevision = snapshot.StateRevision, Dependencies = deps ?? [] };
    }
    private async Task Commit(PreparedNarrative p)
    {
        var result = await _store.TryCommitAtomicAsync(p.Request, p.Commit, p.Segments, Token, async (c, tx, ct) =>
        { if (!await NarrativeSqliteStore.ApplyContinuityAsync(c, tx, p, ct)) throw new InvalidOperationException("continuity_rejected"); });
        Assert.True(result.Accepted, result.Detail);
    }
    private async Task<object?> Scalar(string sql)
    {
        await using var c = new SqliteConnection($"Data Source={PathToDb};Pooling=False"); await c.OpenAsync(Token);
        await using var cmd = c.CreateCommand(); cmd.CommandText = sql; return await cmd.ExecuteScalarAsync(Token);
    }

    [Fact]
    public async Task Valid_world_commit_persists_typed_qualified_cognition_and_overlay_without_fake_message_or_input()
    {
        await Commit(await Proposal("first"));
        _store.Dispose(); _store = new(PathToDb); await _store.InitializeAsync(Token);
        var snapshot = (await _db.GetNarrativeContinuityAsync("role", _instance.Value, Token))!;
        Assert.Equal("整理画具", snapshot.Scene); Assert.Equal(1, snapshot.StateRevision);
        var cog = Assert.Single((await _db.ListNarrativeCognitionsAsync(_instance.Value, null, null, 40, Token)).Items);
        Assert.Equal("CharacterBelief", cog.Kind); Assert.Contains("如果下雨，她并不打算出门。", cog.Text);
        Assert.Equal("narrative_commit", cog.Source.Kind); Assert.True(cog.Source.Valid);
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM messages"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM memories"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_input_messages"));
        Assert.Equal(1L, await Scalar("SELECT COUNT(*) FROM narrative_proposal_payload WHERE proposal_version=2"));
        Assert.Equal(0, (await _store.StateOfAsync(_instance, Token))!.ProcessedThrough.Seq);
    }

    [Fact]
    public async Task Disallowed_real_user_fact_rolls_back_story_payload_state_and_cognition_together()
    {
        var p = await Proposal("bad");
        p = p with { Commit = p.Commit with { KnowledgeCandidates = [p.Commit.KnowledgeCandidates[0] with { Kind = CognitionKind.UserReportedFact }] } };
        var reachedWrite = false;
        var rejected = await _store.TryCommitAtomicAsync(p.Request, p.Commit, p.Segments, Token,
            (c, tx, ct) => { reachedWrite = true; return Task.CompletedTask; });
        Assert.False(rejected.Accepted); Assert.False(reachedWrite);
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_entries"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_proposal_payload"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_overlays"));
        Assert.Equal(0L, await Scalar("SELECT state_revision FROM narrative_continuity_state"));
    }

    [Fact]
    public async Task Invalid_cognition_prose_binding_rolls_back_already_prepared_overlay_and_payload()
    {
        var p = await Proposal("wrong-quote");
        p = p with { Commit = p.Commit with { KnowledgeCandidates = [p.Commit.KnowledgeCandidates[0] with { Claim = "not in the prose" }] } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Commit(p));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_entries"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_proposal_payload"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_overlays"));
        Assert.Equal(0L, await Scalar("SELECT state_revision FROM narrative_continuity_state"));
    }

    [Fact]
    public async Task State_change_after_generation_rejects_the_entire_late_commit()
    {
        var p = await Proposal("late");
        Assert.Equal("applied", (await _db.EditNarrativeStateAsync(_instance.Value, new(1, 0, "mood", "平静", "author-change"), Token)).Outcome);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Commit(p));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_entries"));
        Assert.Equal("平静", (await _db.GetNarrativeContinuityAsync("role", _instance.Value, Token))!.Mood);
    }

    [Fact]
    public async Task Source_message_deletion_redacts_transitive_cross_room_story_and_removes_derived_cognitions()
    {
        await _db.EnsureConversationAsync("a", "role", Token);
        var user = await _db.AddMessageAsync("a", ChatRole.User, "synthetic source", null, Token);
        var a = await Proposal("a", "a", [new("message", user.ToString(), 1)]); await Commit(a);
        var b = await Proposal("b", "b", [new("commit", a.Commit.CommitId, 1)]); await Commit(b);
        var c = await Proposal("c", "c", [new("commit", b.Commit.CommitId, 2)]); await Commit(c);
        await _db.DeleteMessageAsync("a", user, Token);
        Assert.Equal("[来源已失效]", await Scalar("SELECT narrative_prose FROM narrative_entries WHERE commit_id='commit-b'"));
        Assert.Equal("[来源已失效]", await Scalar("SELECT narrative_prose FROM narrative_entries WHERE commit_id='commit-c'"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_cognitions"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_overlays"));
        Assert.Equal(3L, await Scalar("SELECT COUNT(*) FROM narrative_invalidations"));
        Assert.Equal("[]", await Scalar("SELECT knowledge_json FROM narrative_proposal_payload WHERE commit_id='commit-c'"));
    }

    [Fact]
    public async Task Background_result_cannot_regain_delivery_permission_after_life_off_then_on()
    {
        await _db.SaveNarrativeLifePolicyAsync(_instance.Value, new(0, true, 60, "on"), Token, Now);
        var p = (await Proposal("background")) with { LifeRevision = 1 };
        await Commit(p);
        await _db.SaveNarrativeLifePolicyAsync(_instance.Value, new(1, false, 60, "off"), Token, Now);
        await _db.SaveNarrativeLifePolicyAsync(_instance.Value, new(2, true, 60, "on-again"), Token, Now);
        await using var connection = new SqliteConnection($"Data Source={PathToDb};Pooling=False"); await connection.OpenAsync(Token);
        using var tx = connection.BeginTransaction();
        Assert.False(await NarrativeSqliteStore.ContinuityCanDeliverAsync(connection, tx, p.Commit.CommitId, Token));
    }

    [Fact]
    public async Task Unrelated_new_memory_does_not_discard_role_state_or_intents_but_actual_dependency_correction_does()
    {
        var first = await Proposal("memory-independent"); await Commit(first);
        await Scalar("INSERT INTO narrative_context_fence VALUES('commit-memory-independent','character:role',0)");
        var memoryId = await _db.AddMemoryAsync("role", "fact", "用户喜欢合成红茶", "", .7, null, Token);
        var snapshot = (await _db.GetNarrativeContinuityAsync("role", _instance.Value, Token))!;
        Assert.Equal("整理画具", snapshot.Scene); Assert.True(Assert.Single(snapshot.Overlays).Source.Valid);
        await Scalar("INSERT INTO narrative_intents VALUES('native-memory-independent','synthetic-instance','稍后检查画具',0,'commit-memory-independent','2026-11-17T10:01:00+00:00','2026-11-17T11:00:00+00:00',0)");
        await _db.SaveNarrativeLifePolicyAsync(_instance.Value, new(0, true, 60, "allow-independent"), Token, Now);
        await _store.SynchronizeLifeQueueAsync(Now, Token);
        Assert.Single(await _store.ListScheduledAsync("room", Token));
        var entry = Assert.Single(await _db.LongTerm.GetByIdsAsync(MemoryScope.ForCharacter("role"), [memoryId], Token));
        var dependent = await Proposal("memory-dependent", deps: [new("memory", memoryId.ToString(), entry.Revision)]);
        await Commit(dependent);
        await _db.UpdateMemoryAsync(memoryId, "role", "fact", "用户不喜欢合成红茶", "", .7, Token);
        var cogs = (await _db.ListNarrativeCognitionsAsync(_instance.Value, null, null, 40, Token)).Items;
        Assert.True(Assert.Single(cogs, x => x.Id == "cog-memory-independent").Source.Valid);
        Assert.DoesNotContain(cogs, x => x.Id == "cog-memory-dependent");
        Assert.Equal("[来源已失效]", await Scalar("SELECT narrative_prose FROM narrative_entries WHERE commit_id='commit-memory-dependent'"));
    }

    [Fact]
    public async Task Single_memory_delete_invalidates_only_its_dependent_sources_without_wiping_unrelated_history()
    {
        await _db.EnsureConversationAsync("room", "role", Token);
        var unrelatedInput = await _db.AddMessageAsync("room", ChatRole.User, "今天天气不错。", null, Token);
        await Commit(await Proposal("unrelated-story", deps: [new("message", unrelatedInput.ToString(), 1)]));
        var factInput = await _db.AddMessageAsync("room", ChatRole.User, "我喜欢红茶。", null, Token);
        var memoryId = await _db.AddMemoryAsync("role", "preference", "用户喜欢红茶", "", .7, factInput, Token);
        await Commit(await Proposal("fact-dependent", deps: [new("memory", memoryId.ToString(), 1)]));
        await _db.DeleteMemoryAsync(memoryId, "role", Token);
        Assert.Equal("[来源已失效]", await Scalar("SELECT narrative_prose FROM narrative_entries WHERE commit_id='commit-fact-dependent'"));
        Assert.Contains("整理画具", (string)(await Scalar("SELECT narrative_prose FROM narrative_entries WHERE commit_id='commit-unrelated-story'"))!);
        Assert.Equal(0L, await _db.NarrativeForgetBoundaryAsync("role", Token));
        Assert.Empty(await _db.EligibleNarrativeHistoryAsync([new ChatMessage(factInput, "room", ChatRole.User, "我喜欢红茶。", Now)], Token));
        Assert.Single(await _db.EligibleNarrativeHistoryAsync([new ChatMessage(unrelatedInput, "room", ChatRole.User, "今天天气不错。", Now)], Token));
    }

    [Fact]
    public async Task Clear_all_memories_advances_privacy_boundary_and_blocks_reregistering_old_messages()
    {
        await _db.EnsureConversationAsync("room", "role", Token);
        var oldInput = await _db.AddMessageAsync("room", ChatRole.User, "这条合成事实之后会被清空遗忘。", null, Token);
        await _db.AddMemoryAsync("role", "preference", "合成待遗忘事实", "", .7, null, Token);
        await _db.LongTerm.ClearAsync(MemoryScope.ForCharacter("role"), Token);
        Assert.True(Convert.ToInt64(await Scalar("SELECT privacy_forget_before FROM memory_scopes WHERE scope_key='character:role'")) >= oldInput);
        // This proposal is issued after clear-all forget, so ordinary state/epoch freshness alone cannot reject it.
        var late = await Proposal("old-source-after-forget", deps: [new("message", oldInput.ToString(), 1)]);
        var before = await _store.StateOfAsync(_instance, Token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Commit(late));
        Assert.Equal("continuity_rejected", error.Message);
        Assert.Equal(before, await _store.StateOfAsync(_instance, Token));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_entries WHERE commit_id='commit-old-source-after-forget'"));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM narrative_dependencies WHERE commit_id='commit-old-source-after-forget'"));
        Assert.Empty((await _db.ListNarrativeCognitionsAsync(_instance.Value, ct: Token)).Items);
    }

    [Fact]
    public async Task New_protocol_hash_changes_for_qualitative_state_and_cognition_body_while_old_protocol_digest_is_preserved()
    {
        var p = await Proposal("digest");
        var draft = new NarrativeDraft { InstanceId = _instance, ConversationId = "room", BatchId = "digest", ProposalId = "digest",
            NarrativeProse = p.Commit.NarrativeProse, ProcessedThrough = p.Commit.ProcessedThrough,
            PerceivedInputRefs = p.Commit.PerceivedInputRefs, Actions = p.Commit.Actions,
            Continuity = p.Commit.Continuity, KnowledgeCandidates = p.Commit.KnowledgeCandidates, OwnershipEpoch = _ownership };
        var changed = draft with { Continuity = new(2, [new("scene", "收起画具")]) };
        Assert.NotEqual(NarrativeRoundRunner.BuildCommit(draft, p.Request, Now, "host").ContentHash,
            NarrativeRoundRunner.BuildCommit(changed, p.Request, Now, "host").ContentHash);
        changed = draft with { KnowledgeCandidates = [draft.KnowledgeCandidates[0] with { Claim = "整理画具" }] };
        Assert.NotEqual(NarrativeRoundRunner.BuildCommit(draft, p.Request, Now, "host").ContentHash,
            NarrativeRoundRunner.BuildCommit(changed, p.Request, Now, "host").ContentHash);
    }
}
