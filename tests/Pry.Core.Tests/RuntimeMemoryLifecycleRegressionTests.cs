using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative.Storage;
using Pry.Core.Runtime;
using Xunit;

namespace Pry.Core.Tests;

// PRY-02: production SQLite transaction boundaries, with synthetic history only.
public sealed class RuntimeMemoryLifecycleRegressionTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-runtime-memory-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "memory.db");
    private MemoryDatabase _db = null!;
    private SqliteMemoryRepository Repo => _db.LongTerm;
    private readonly MemoryScope _scope = MemoryScope.ForCharacter("pry");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly ConsolidationPolicy Policy = new(DelaySeconds: 0, LeaseSeconds: 10);

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _db = new(Database);
        await _db.InitializeAsync(Token);
        await Room("a");
        await Room("b");
    }

    public ValueTask DisposeAsync()
    {
        SqliteTestPools.Clear(Database);
        Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }

    private async Task Room(string id)
    {
        await _db.EnsureConversationAsync(id, _scope.CharacterId, Token);
        await _db.SaveRuntimeStateAsync(id, new(0, false, DateTimeOffset.UtcNow, 0), Token);
    }

    private Task<long> User(string room, string content = "我喜欢后摇") =>
        _db.AddMessageAsync(room, ChatRole.User, content, null, Token);

    private Task<DeliveryPermission> Plan(long input, RuntimePlannedMessage[] messages, string room = "a",
        string source = MessageSources.ModelReply) =>
        _db.RequestRuntimeDeliveryAsync(room, new(1, 1, 0), 0, messages.Length,
            source, null, messages, Token, _scope, [input]);

    private async Task<SqliteConnection> Open()
    {
        var c = new SqliteConnection($"Data Source={Database};Pooling=False");
        await c.OpenAsync(Token);
        await using var pragma = c.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(Token);
        return c;
    }

    private async Task Run(string sql, params (string Name, object Value)[] args)
    {
        await using var c = await Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg.Name, arg.Value);
        await cmd.ExecuteNonQueryAsync(Token);
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var c = await Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(Token);
    }

    private async Task<long> Number(string sql) => Convert.ToInt64(await Scalar(sql) ?? 0L);

    [Fact]
    public async Task Runtime_final_actual_delivery_queues_real_input_and_output_ids_exactly_once()
    {
        var input = await User("a");
        RuntimePlannedMessage[] messages = [new(0, "好的。", null), new(1, "记住了。", null)];
        var permission = await Plan(input, messages);
        Assert.True(permission.Approved);
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM memory_turn_sources"));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM memory_candidates"));
        Assert.Null(await _db.CommitRuntimeBubbleAsync(permission, 1, messages[1], Token));
        var first = await _db.CommitRuntimeBubbleAsync(permission, 0, messages[0], Token);
        Assert.NotNull(first);
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM memory_candidates"));
        Assert.Null(await _db.CommitRuntimeBubbleAsync(permission, 0, messages[0], Token));
        var last = await _db.CommitRuntimeBubbleAsync(permission, 1, messages[1], Token);
        Assert.NotNull(last);
        Assert.Null(await _db.CommitRuntimeBubbleAsync(permission, 1, messages[1], Token));
        var job = Assert.IsType<MemoryJob>(await Repo.ClaimAsync(Policy, DateTimeOffset.UtcNow.AddSeconds(1), Token));
        Assert.Equal(new[] { input }, job.Turn.InputMessageIds);
        Assert.Equal(new[] { first!.Value, last!.Value }, job.Turn.DeliveredMessageIds);
        Assert.Equal("a", job.Turn.ConversationId);
        Assert.Equal(_scope, job.Turn.Scope);
        Assert.True(await Repo.CompleteAsync(job, await new ExplicitFactExtractor().ExtractAsync(job, Token), DateTimeOffset.UtcNow, Token));
        var fact = Assert.Single(await Repo.ListAsync(_scope, Token));
        Assert.Equal("用户喜欢后摇", fact.Record.Summary);
        Assert.Equal(input, Assert.Single(fact.Evidence).MessageId);
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM memory_candidates"));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM memory_turn_sources"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("other_room")]
    [InlineData("assistant")]
    [InlineData("duplicate")]
    [InlineData("wrong_character")]
    public async Task Runtime_provenance_is_validated_before_any_plan_is_committed(string kind)
    {
        var actual = await User("a");
        long[] ids = kind switch
        {
            "missing" => [long.MaxValue],
            "other_room" => [await User("b")],
            "assistant" => [await _db.AddMessageAsync("a", ChatRole.Assistant, "不是用户输入", null, Token)],
            "duplicate" => [actual, actual],
            _ => [actual]
        };
        var scope = kind == "wrong_character" ? MemoryScope.ForCharacter("other") : _scope;
        await Assert.ThrowsAsync<ArgumentException>(() => _db.RequestRuntimeDeliveryAsync("a", new(1, 1, 0),
            0, 1, MessageSources.ModelReply, null, [new(0, "收到", null)], Token, scope, ids));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM reply_plans"));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM memory_turn_sources"));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM memory_candidates"));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("sentinel")]
    [InlineData("sticker")]
    [InlineData("proactive")]
    [InlineData("stale")]
    public async Task Runtime_non_completed_or_non_visible_reply_never_teaches_facts(string kind)
    {
        var input = await User("a");
        RuntimePlannedMessage[] messages = kind switch
        {
            "partial" => [new(0, "第一句", null), new(1, "第二句", null)],
            "sentinel" => [new(0, "……", null)],
            "sticker" => [new(0, null, "synthetic-sticker")],
            _ => [new(0, "收到", null)]
        };
        var permission = await Plan(input, messages, source: kind == "proactive" ? MessageSources.Proactive : MessageSources.ModelReply);
        if (kind == "stale") await _db.BumpRuntimeEpochAsync("a", Token);
        var delivered = await _db.CommitRuntimeBubbleAsync(permission, 0, messages[0], Token);
        if (kind == "stale") Assert.Null(delivered); else Assert.NotNull(delivered);
        if (kind == "partial") await _db.AbandonRuntimePlanAsync(permission, 1, Token);
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM memory_candidates"));
        Assert.Empty(await Repo.ListAsync(_scope, Token));
    }

    [Fact]
    public async Task Runtime_delivery_and_candidate_rollback_together_on_storage_failure()
    {
        var input = await User("a");
        RuntimePlannedMessage message = new(0, "收到", null);
        var permission = await Plan(input, [message]);
        await Run("CREATE TRIGGER test_fail_candidate BEFORE INSERT ON memory_candidates BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => _db.CommitRuntimeBubbleAsync(permission, 0, message, Token));
        Assert.Single(await _db.GetRecentMessagesAsync("a", 10, Token));
        Assert.Equal("pending", await Scalar("SELECT state FROM planned_messages"));
        Assert.Equal("open", await Scalar("SELECT status FROM reply_plans"));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM memory_turn_deliveries"));
        await Run("DROP TRIGGER test_fail_candidate");
        Assert.NotNull(await _db.CommitRuntimeBubbleAsync(permission, 0, message, Token));
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM memory_candidates"));
    }

    [Fact]
    public async Task Caller_owned_transaction_can_rollback_plan_and_delivery_without_hidden_commit()
    {
        var input = await User("a");
        RuntimePlannedMessage message = new(0, "收到", null);
        await using (var c = await Open())
        await using (var tx = (SqliteTransaction)await c.BeginTransactionAsync(Token))
        {
            var permission = await _db.RequestRuntimeDeliveryInTransactionAsync(c, tx, "a", new(1, 1, 0),
                0, 1, MessageSources.ModelReply, null, [message], Token, _scope, [input]);
            Assert.True(permission.Approved);
            Assert.NotNull(await _db.CommitRuntimeBubbleInTransactionAsync(c, tx, permission, 0, message, Token));
            await tx.RollbackAsync(Token);
        }
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM reply_plans"));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM memory_candidates"));
        Assert.Single(await _db.GetRecentMessagesAsync("a", 10, Token));
        await using var next = await Open();
        await using var nextTx = (SqliteTransaction)await next.BeginTransactionAsync(Token);
        var denied = await _db.RequestRuntimeDeliveryInTransactionAsync(next, nextTx, "absent", new(2, 1, 0),
            0, 1, MessageSources.ModelReply, null, [message], Token);
        Assert.False(denied.Approved);
        Assert.Null(await _db.CommitRuntimeBubbleInTransactionAsync(next, nextTx, denied, 0, message, Token));
        await using var write = next.CreateCommand();
        write.Transaction = nextTx;
        write.CommandText = "UPDATE conversations SET title='caller still owns transaction' WHERE id='b'";
        Assert.Equal(1, await write.ExecuteNonQueryAsync(Token));
        await nextTx.CommitAsync(Token);
        Assert.Equal("caller still owns transaction", await Scalar("SELECT title FROM conversations WHERE id='b'"));
    }

    [Fact]
    public async Task Conversation_delete_fences_legacy_and_runtime_late_writers_across_reinitialization()
    {
        var input = await User("a");
        RuntimePlannedMessage message = new(0, "迟到回复", null);
        var permission = await Plan(input, [message]);
        var snapshot = Assert.IsType<ConversationMutationSnapshot>(await _db.DeleteMessageAsync("a", input, Token));
        await _db.DeleteConversationAsync("a", Token);
        await Assert.ThrowsAsync<ConversationDeletedException>(() => _db.AddMessageAsync("a", ChatRole.Assistant, "迟到", null, Token));
        await Assert.ThrowsAsync<ConversationDeletedException>(() => _db.EnsureConversationAsync("a", "pry", Token));
        await Assert.ThrowsAsync<ConversationDeletedException>(() => _db.CreateReplyPlanAsync("a", [], Token));
        await Assert.ThrowsAsync<ConversationDeletedException>(() => _db.RestoreConversationMutationAsync(snapshot, Token));
        Assert.Null(await _db.CommitRuntimeBubbleAsync(permission, 0, message, Token));
        var denied = await Plan(input, [message]);
        Assert.False(denied.Approved);
        Assert.Equal("conversation_deleted", denied.Reason);
        await _db.InitializeAsync(Token);
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM conversations WHERE id='a'"));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM messages WHERE conversation_id='a'"));
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM conversation_deletion_fence WHERE conversation_id='a'"));
        Assert.True(await _db.ReadRuntimeEpochAsync("a", Token) > permission.FenceEpoch);
        // Legacy callers may still create a genuinely new identity; deletion is the distinction.
        await _db.AddMessageAsync("new-legacy", ChatRole.User, "新会话", null, Token);
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM conversations WHERE id='new-legacy'"));
    }

    [Fact]
    public async Task Undo_compare_and_set_preserves_newer_manual_state_and_new_evidence_together()
    {
        await Repo.BindConversationAsync(_scope, "a", Token);
        var oldInput = await User("a");
        var output = await _db.AddMessageAsync("a", ChatRole.Assistant, "收到", null, Token);
        Assert.True((await Repo.EnqueueAsync(new(_scope, "a", "synthetic-learn", [oldInput], [output]),
            Policy, DateTimeOffset.UtcNow, Token)).Accepted);
        var job = Assert.IsType<MemoryJob>(await Repo.ClaimAsync(Policy, DateTimeOffset.UtcNow.AddSeconds(1), Token));
        Assert.True(await Repo.CompleteAsync(job, await new ExplicitFactExtractor().ExtractAsync(job, Token), DateTimeOffset.UtcNow, Token));
        var before = Assert.Single(await Repo.ListAsync(_scope, Token));
        var snapshot = Assert.IsType<ConversationMutationSnapshot>(await _db.DeleteMessageAsync("a", oldInput, Token));
        await Repo.ConfirmKeepAsync(_scope, before.Record.Id, Token);
        await Repo.SaveManualAsync(_scope, "preference", "用户现在喜欢红茶", "new", .9, before.Record.Id, Token);
        var freshInput = await User("b", "我现在喜欢红茶");
        // This SQL constructs a concurrent later writer's state, rather than simulating a UI action.
        await Run("INSERT INTO memory_evidence(memory_id,message_id,conversation_id,excerpt) VALUES($m,$i,'b','我现在喜欢红茶')",
            ("$m", before.Record.Id), ("$i", freshInput));
        var concurrent = Assert.Single(await Repo.ListAsync(_scope, Token));
        await _db.RestoreConversationMutationAsync(snapshot, Token);
        var after = Assert.Single(await Repo.ListAsync(_scope, Token));
        Assert.Equal(concurrent.Revision, after.Revision);
        Assert.Equal(concurrent.Status, after.Status);
        Assert.Equal(concurrent.Confidence, after.Confidence);
        Assert.Equal(concurrent.Record, after.Record);
        Assert.Equal(concurrent.Evidence, after.Evidence);
        Assert.Equal(freshInput, Assert.Single(after.Evidence).MessageId);
        Assert.DoesNotContain(after.Evidence, e => e.MessageId == oldInput);
        Assert.Contains(await _db.GetRecentMessagesAsync("a", 10, Token), m => m.Id == oldInput);
    }

    [Fact]
    public async Task Version_10_migration_adds_persistent_fence_idempotently_without_losing_history()
    {
        var input = await User("a");
        await Run("DROP TABLE conversation_deletion_fence; UPDATE schema_info SET version=10;");
        await _db.InitializeAsync(Token);
        Assert.Equal(input, Assert.Single(await _db.GetRecentMessagesAsync("a", 10, Token)).Id);
        await _db.DeleteConversationAsync("a", Token);
        await _db.InitializeAsync(Token);
        await _db.InitializeAsync(Token);
        Assert.Equal(MemoryDatabase.SchemaVersion, await _db.GetSchemaVersionAsync(Token));
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM conversation_deletion_fence WHERE conversation_id='a'"));
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM conversations WHERE id='b'"));
        Assert.Equal(0, await Number($"SELECT COUNT(*) FROM messages WHERE id={input}"));
    }

    [Fact]
    public async Task Legacy_orphan_recovery_recovers_only_identities_that_were_never_deleted()
    {
        await _db.DeleteConversationAsync("a", Token);
        // Construct an imported/old orphan row directly: normal application writers are fenced already.
        await Run("""
            INSERT INTO messages(conversation_id,role,content,source,created_at)
            VALUES('a','user','deleted orphan','user','2026-11-11T00:00:00Z'),
              ('old-import','user','legitimate legacy import','user','2026-11-11T00:00:00Z');
            """);
        await _db.InitializeAsync(Token);
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM conversations WHERE id='a'"));
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM conversations WHERE id='old-import'"));
        await Assert.ThrowsAsync<ConversationDeletedException>(() => _db.EnsureConversationAsync("a", "pry", Token));
    }

    [Fact]
    public async Task Delete_failure_rolls_back_fence_and_epoch_with_history_and_allows_retry()
    {
        var input = await User("a");
        await Run("CREATE TRIGGER test_fail_delete BEFORE DELETE ON messages BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => _db.DeleteConversationAsync("a", Token));
        Assert.Equal(0, await Number("SELECT COUNT(*) FROM conversation_deletion_fence WHERE conversation_id='a'"));
        Assert.Equal(0, await _db.ReadRuntimeEpochAsync("a", Token));
        Assert.Equal(input, Assert.Single(await _db.GetRecentMessagesAsync("a", 10, Token)).Id);
        await _db.EnsureConversationAsync("a", "pry", Token);
        await Run("DROP TRIGGER test_fail_delete");
        await _db.DeleteConversationAsync("a", Token);
        Assert.Empty(await _db.GetRecentMessagesAsync("a", 10, Token));
        Assert.Equal(1, await Number("SELECT COUNT(*) FROM conversation_deletion_fence WHERE conversation_id='a'"));
    }

    [Theory]
    [InlineData("conversation")]
    [InlineData("single")]
    [InlineData("following")]
    [InlineData("undo")]
    public async Task Record_mutations_redact_optional_narrative_copies_without_rewinding_identity(string mutation)
    {
        var input = await User("a");
        ConversationMutationSnapshot? snapshot = null;
        if (mutation == "undo") snapshot = await _db.DeleteMessageAsync("a", input, Token);
        // Populate the real optional schema with one synthetic pending commit and its dependent rows.
        await Run(NarrativeStorageSchema.BaselineDdl);
        await Run("""
            INSERT INTO character_instance(local_user_id,character_id,instance_id,provenance,mapping_contract_version,
              story_version,processed_through_seq,last_commit_id) VALUES('u','pry','i',0,1,7,42,'commit');
            INSERT INTO narrative_entries VALUES('commit','i','a','batch','removed input copy','[]',42,'[]','[]',6,0,1,1,'hash','writer','2026-11-11T00:00:00Z','proposal',1);
            INSERT INTO narrative_outbox VALUES('commit','act',0,'i','a',0,'pending copy',NULL,1,NULL,NULL);
            INSERT INTO narrative_intents VALUES('intent','i','topic',0,'commit',NULL,NULL,0);
            INSERT INTO narrative_input_receipts(instance_id,commit_id,batch_id,processed_through_seq,consumed_input_seqs,received_at_utc)
              VALUES('i','commit','batch',42,'[]','2026-11-11T00:00:00Z');
            """);
        if (mutation == "conversation") await _db.DeleteConversationAsync("a", Token);
        else if (mutation == "single") await _db.DeleteMessageAsync("a", input, Token);
        else if (mutation == "following") await _db.DeleteMessageAndFollowingAsync("a", input, Token);
        else await _db.RestoreConversationMutationAsync(snapshot!, Token);
        foreach (var table in new[] { "narrative_entries", "narrative_outbox", "narrative_intents", "narrative_input_receipts" })
            Assert.Equal(0, await Number($"SELECT COUNT(*) FROM {table}"));
        Assert.Equal("i", await Scalar("SELECT instance_id FROM character_instance"));
        Assert.Equal(7, await Number("SELECT story_version FROM character_instance"));
        Assert.Equal(42, await Number("SELECT processed_through_seq FROM character_instance"));
        Assert.Equal(DBNull.Value, await Scalar("SELECT last_commit_id FROM character_instance"));
        // Schema14 owns native tables from startup, so the initial deletion and the undo each fence once.
        Assert.Equal(mutation == "undo" ? 2 : 1, await Number("SELECT deletion_epoch FROM narrative_conversation_deletion_epoch WHERE conversation_id='a'"));
    }
}
