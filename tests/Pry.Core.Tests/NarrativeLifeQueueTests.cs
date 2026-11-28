using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Pry.Core.Narrative.Storage;
using Xunit;

namespace Pry.Core.Tests;

// Real schema/transactions with synthetic commits, not a claim of model/HTTP production wiring.
public sealed class NarrativeLifeQueueTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-life-queue-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_root, "memory.db");
    private MemoryDatabase _database = null!;
    private NarrativeSqliteStore _store = null!;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = new(DatabasePath); await _database.InitializeAsync(Token);
        await _database.EnsureConversationAsync("room-a", "pry", Token);
        await _database.EnsureConversationAsync("room-b", "pry", Token);
        _store = new(DatabasePath); await _store.InitializeAsync(Token);
        await Run("""
            INSERT INTO character_instance(local_user_id,character_id,instance_id,provenance,mapping_contract_version,
              story_version,processed_through_seq,last_commit_id) VALUES('local','pry','instance',0,1,1,0,'source-a');
            INSERT INTO narrative_life_policy VALUES('instance',1,1,7200);
            INSERT INTO narrative_continuity_state VALUES('instance','synthetic-canon',1,0,$now);
            """);
        await Source("source-a", "room-a"); await Source("source-b", "room-b");
    }

    public ValueTask DisposeAsync()
    {
        _store.Dispose(); SqliteTestPools.Clear(DatabasePath); Directory.Delete(_root, true); return ValueTask.CompletedTask;
    }

    private async Task Run(string sql, params (string Key, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False;Foreign Keys=True");
        await connection.OpenAsync(Token); await using var command = connection.CreateCommand(); command.CommandText = sql;
        command.Parameters.AddWithValue("$now", _now.ToUniversalTime().ToString("O"));
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value);
        await command.ExecuteNonQueryAsync(Token);
    }

    private Task Source(string id, string room) => Run("""
        INSERT INTO narrative_entries(commit_id,instance_id,conversation_id,batch_id,narrative_prose,actions_json,
          processed_through_seq,perceived_input_seqs,consumed_input_seqs,expected_story_version,deletion_epoch,
          ownership_epoch,contract_version,content_hash,committed_by_writer,committed_at_utc,proposal_id,max_outbound_segments)
        VALUES($id,'instance',$room,'batch-'||$id,'合成已完成场景','[]',0,'','',0,0,0,1,$id,'writer',$now,'proposal-'||$id,1);
        INSERT INTO narrative_commit_state VALUES($id,'instance',1,0,NULL,0);
        """, ("$id", id), ("$room", room));

    private Task Native(string id, string source = "source-a") => Run("""
        INSERT INTO narrative_intents VALUES($id,'instance','合成未完成事项',0,$source,$due,$expires,1)
        """, ("$id", id), ("$source", source), ("$due", _now.AddMinutes(-1).ToString("O")), ("$expires", _now.AddHours(1).ToString("O")));

    private Task MotiveAndCursor() => Run("""
        INSERT INTO narrative_overlays(id,instance_id,domain,text,source_commit_id,source_revision,base_canon_revision,
          applied_state_revision,status) VALUES('motive','instance','motive','她想整理合成书架','source-a',1,1,0,'active');
        INSERT INTO narrative_life_cursor(instance_id,conversation_id,source_commit_id,next_due_at,state)
          VALUES('instance','room-a','source-a',$old,'idle')
        """, ("$old", _now.AddDays(-30).ToString("O")));

    [Fact]
    public async Task Native_intent_joins_the_existing_queue_without_inventing_a_user_message()
    {
        await Native("native-a"); await _store.SynchronizeLifeQueueAsync(_now, Token);
        var intent = Assert.Single(await _store.ListScheduledAsync("room-a", Token));
        Assert.Equal("narrative_commit", intent.SourceKind); Assert.Null(intent.SourceMessageId);
        Assert.Equal("source-a", intent.SourceCommitId); Assert.True(await _store.IsScheduledSourceValidAsync(intent.Id, Token));
        Assert.Empty(await _database.GetRecentMessagesAsync("room-a", 10, Token));
        _store.Dispose(); _store = new(DatabasePath); await _store.InitializeAsync(Token);
        await _store.SynchronizeLifeQueueAsync(_now.AddMinutes(1), Token);
        Assert.Equal(intent.Id, Assert.Single(await _store.ListScheduledAsync("room-a", Token)).Id);
    }

    [Fact]
    public async Task Life_disabled_keeps_cancelable_native_metadata_without_scene_work_and_long_offline_gap_produces_one_current_scene()
    {
        await Native("native-a"); await MotiveAndCursor();
        await Run("UPDATE narrative_life_policy SET enabled=0");
        await _store.SynchronizeLifeQueueAsync(_now, Token);
        var paused = Assert.Single(await _store.ListScheduledAsync(null, Token));
        Assert.Equal("narrative_commit", paused.SourceKind);
        Assert.Equal("pending", paused.State);
        Assert.Equal("life_disabled", paused.Reason);
        Assert.Null(paused.SourceMessageId);
        Assert.Equal(0, (await _store.ScheduledUsageAsync("pry", _now.AddDays(-1), Token)).Attempts);
        Assert.Empty(await _database.GetRecentMessagesAsync("room-a", 10, Token));
        await Run("UPDATE narrative_life_policy SET enabled=1,revision=revision+1");
        await _store.SynchronizeLifeQueueAsync(_now, Token);
        var items = await _store.ListScheduledAsync(null, Token);
        Assert.Equal(2, items.Count);
        Assert.Equal("awaiting_due", Assert.Single(items, x => x.SourceKind == "narrative_commit").Reason);
        var scene = Assert.Single(items, x => x.SourceKind == "scene");
        Assert.Null(scene.SourceMessageId); Assert.Equal(_now, scene.DueAt); Assert.Equal(_now.AddDays(1), scene.ExpiresAt);
        Assert.Contains("书架", scene.Topic); Assert.Equal("source-a", scene.SourceCommitId);
        await _store.SynchronizeLifeQueueAsync(_now.AddDays(2), Token);
        Assert.Equal(2, (await _store.ListScheduledAsync(null, Token)).Count);
        Assert.Empty(await _database.GetRecentMessagesAsync("room-a", 10, Token));
    }

    [Fact]
    public async Task Pending_or_cancelled_outbound_source_cannot_authorize_a_native_intent()
    {
        await Native("native-a");
        await Run("INSERT INTO narrative_outbox VALUES('source-a','action',0,'instance','room-a',0,'未送达合成文本',NULL,0,NULL,NULL)");
        await _store.SynchronizeLifeQueueAsync(_now, Token); Assert.Empty(await _store.ListScheduledAsync(null, Token));
        await Run("UPDATE narrative_outbox SET state=2,cancel_reason='user_cancelled'");
        await _store.SynchronizeLifeQueueAsync(_now, Token); Assert.Empty(await _store.ListScheduledAsync(null, Token));
    }

    [Fact]
    public async Task Unattributed_legacy_native_source_is_not_silently_promoted_into_autonomous_life()
    {
        await Run("DELETE FROM narrative_commit_state WHERE commit_id='source-a'");
        await Native("legacy-native"); await _store.SynchronizeLifeQueueAsync(_now, Token);
        Assert.Empty(await _store.ListScheduledAsync(null, Token));
    }

    [Fact]
    public async Task Source_invalidation_cancels_queued_intent_and_prevents_claim_or_late_completion()
    {
        await Native("native-a"); await _store.SynchronizeLifeQueueAsync(_now, Token);
        Assert.True(await _store.ClaimScheduledAsync("native-a", _now, Token, "lease-a"));
        await Run("INSERT INTO narrative_invalidations VALUES('source-a','synthetic_forget',$now)");
        Assert.False(await _store.IsScheduledSourceValidAsync("native-a", Token));
        Assert.False(await _store.ClaimScheduledAsync("native-a", _now, Token, "lease-b"));
        await _store.SetScheduledOutcomeAsync("native-a", "advanced", "late_success", _now, Token, "lease-a");
        Assert.Equal("cancelled", Assert.Single(await _store.ListScheduledAsync(null, Token)).State);
    }

    [Fact]
    public async Task Claim_token_CAS_and_restart_do_not_allow_an_old_result_to_advance_or_refund_a_claim()
    {
        await Native("native-a"); await _store.SynchronizeLifeQueueAsync(_now, Token);
        Assert.True(await _store.ClaimScheduledAsync("native-a", _now, Token, "lease-a"));
        Assert.False(await _store.ClaimScheduledAsync("native-a", _now, Token, "lease-b"));
        await _store.SetScheduledOutcomeAsync("native-a", "failed", "wrong_lease", _now, Token, "lease-b");
        Assert.Equal("evaluating", Assert.Single(await _store.ListScheduledAsync(null, Token)).State);
        _store.Dispose(); _store = new(DatabasePath); await _store.InitializeAsync(Token); await _store.RecoverScheduledAsync(Token);
        await _store.SetScheduledOutcomeAsync("native-a", "advanced", "late_success", _now, Token, "lease-a");
        Assert.Equal("cancelled", Assert.Single(await _store.ListScheduledAsync(null, Token)).State);
        var usage = await _store.ScheduledUsageAsync("pry", _now.AddDays(-1), Token);
        Assert.Equal(1, usage.Attempts); Assert.Equal(0, usage.SentToday); Assert.Null(usage.LastSent);
    }

    [Fact]
    public async Task Native_and_scene_work_share_the_same_64_pending_capacity()
    {
        for (var index = 0; index < 65; index++) await Native("native-" + index);
        await MotiveAndCursor();
        await _store.SynchronizeLifeQueueAsync(_now, Token);
        Assert.Equal(64, (await _store.ListScheduledAsync(null, Token)).Count);
        await _store.SynchronizeLifeQueueAsync(_now.AddMinutes(1), Token);
        Assert.Equal(64, (await _store.ListScheduledAsync(null, Token)).Count);
    }

    [Fact]
    public async Task Due_room_order_uses_persisted_last_attempt_instead_of_always_running_the_oldest_room_again()
    {
        await Native("a-1"); await Native("a-2"); await Native("b-1", "source-b");
        await _store.SynchronizeLifeQueueAsync(_now, Token);
        Assert.True(await _store.ClaimScheduledAsync("a-1", _now, Token, "lease-a"));
        await _store.SetScheduledOutcomeAsync("a-1", "advanced", "world_updated", _now, Token, "lease-a");
        _store.Dispose(); _store = new(DatabasePath); await _store.InitializeAsync(Token);
        var pending = await _store.ListScheduledAsync(null, Token, pendingOnly: true);
        Assert.Equal("room-b", pending[0].ConversationId); Assert.Equal("room-a", pending[1].ConversationId);
    }
}
