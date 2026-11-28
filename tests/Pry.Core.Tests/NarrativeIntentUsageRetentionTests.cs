using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative.Storage;
using Pry.Core.Runtime;
using Xunit;

namespace Pry.Core.Tests;

// Real SQLite storage transactions with synthetic source/scene fixtures, not an HTTP/scheduler proof.
public sealed class NarrativeIntentUsageRetentionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivered_usage_and_call_budget_survive_source_record_or_conversation_deletion_and_restart(bool wholeConversation)
    {
        await using var f = await Fixture.CreateAsync();
        var intent = await f.RegisterAndClaimAsync();
        var delivered = await f.DeliverAsync(intent);
        Assert.True(delivered > 0);
        if (wholeConversation) await f.Database.DeleteConversationAsync("room", Token);
        else await f.Database.DeleteMessageAsync("room", f.SourceId, Token);
        Assert.Equal(0, await f.CountAsync("SELECT COUNT(*) FROM narrative_entries"));
        Assert.Equal(0, await f.CountAsync("SELECT COUNT(*) FROM narrative_intents"));
        Assert.Equal(0, await f.CountAsync("SELECT COUNT(*) FROM narrative_intent_execution"));
        await f.RestartAsync();
        var usage = await f.Store.ScheduledUsageAsync("pry", f.DayStart, Token);
        Assert.Equal(1, usage.Attempts);
        Assert.Equal(1, usage.SentToday);
        Assert.Equal(delivered, usage.LastSent);
        Assert.Equal(f.Now, usage.LastAttempt);
        var policy = new ProactivePolicy("pry", "new-room", true, DailyLimit: 1, QuietHoursEnabled: false);
        Assert.Equal("daily_limit", ProactivePolicyRules.Evaluate(policy, f.Now.AddMinutes(1), true, false,
            TimeSpan.FromHours(1), true, false, usage.LastAttempt, usage.Attempts, false).Reason);
    }

    [Fact]
    public async Task Interrupted_claim_keeps_spent_call_budget_after_source_deletion_without_inventing_a_delivery()
    {
        await using var f = await Fixture.CreateAsync();
        var intent = await f.RegisterAndClaimAsync();
        Assert.False(await f.Store.ClaimScheduledAsync(intent.Id, f.Now, Token));
        await f.Store.RecoverScheduledAsync(Token);
        Assert.Equal("cancelled", Assert.Single(await f.Store.ListScheduledAsync("room", Token)).State);
        await f.Database.DeleteMessageAsync("room", f.SourceId, Token);
        await f.RestartAsync();
        var usage = await f.Store.ScheduledUsageAsync("pry", f.DayStart, Token);
        Assert.Equal(1, usage.Attempts);
        Assert.Equal(0, usage.SentToday);
        Assert.Null(usage.LastSent);
        Assert.Equal(f.Now, usage.LastAttempt);
        Assert.Equal(1, await f.CountAsync("SELECT COUNT(*) FROM narrative_intent_usage"));
    }

    [Fact]
    public async Task Preexisting_started_execution_is_backfilled_once_before_its_private_source_can_be_removed()
    {
        await using var f = await Fixture.CreateAsync();
        await f.RegisterAndClaimAsync();
        // Synthetic old-version state: an existing started execution, without the newly introduced usage ledger.
        await f.RunAsync("DROP TABLE narrative_intent_usage");
        await f.RestartAsync();
        await f.RestartAsync();
        Assert.Equal(1, await f.CountAsync("SELECT COUNT(*) FROM narrative_intent_usage"));
        await f.Database.DeleteConversationAsync("room", Token);
        await f.RestartAsync();
        var usage = await f.Store.ScheduledUsageAsync("pry", f.DayStart, Token);
        Assert.Equal(1, usage.Attempts);
        Assert.Equal(0, usage.SentToday);
        Assert.Equal(f.Now, usage.LastAttempt);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pry-intent-usage-" + Guid.NewGuid().ToString("N"));
        private string Path => System.IO.Path.Combine(_root, "memory.db");
        public MemoryDatabase Database { get; private set; } = null!;
        public NarrativeSqliteStore Store { get; private set; } = null!;
        public long SourceId { get; private set; }
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow.AddSeconds(2);
        public DateTimeOffset DayStart => new(Now.Year, Now.Month, Now.Day, 0, 0, 0, TimeSpan.Zero);

        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            try
            {
                f.Database = new(f.Path);
                await f.Database.InitializeAsync(Token);
                await f.Database.EnsureConversationAsync("room", "pry", Token);
                await f.Database.SaveRuntimeStateAsync("room", new(0, false, f.Now, 0), Token);
                f.SourceId = await f.Database.AddMessageAsync("room", ChatRole.User, "合成续聊主题", null, Token);
                f.Store = new(f.Path);
                await f.Store.InitializeAsync(Token);
                // A completed silent source is valid: there are no pending/cancelled outbound actions.
                await f.RunAsync("""
                    INSERT INTO character_instance(local_user_id,character_id,instance_id,provenance,mapping_contract_version,
                      story_version,processed_through_seq,last_commit_id) VALUES('local','pry','instance',0,1,1,1,'source');
                    INSERT INTO narrative_entries VALUES('source','instance','room','batch','合成已完成场景','[]',1,'1','1',0,0,0,1,'synthetic','writer','2026-11-11T00:00:00Z','proposal',1);
                    INSERT INTO narrative_input_messages VALUES('source',1,$message,'room');
                    """, ("$message", f.SourceId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }

        public async Task<ScheduledNarrativeIntent> RegisterAndClaimAsync()
        {
            var intent = (await Store.RegisterFollowupAsync("room", SourceId, "request", Now.AddSeconds(-1), Now.AddHours(1), Token))!;
            Assert.NotNull(intent);
            Assert.True(await Store.ClaimScheduledAsync(intent.Id, Now, Token));
            return intent;
        }

        public async Task<long> DeliverAsync(ScheduledNarrativeIntent intent)
        {
            RuntimePlannedMessage message = new(0, "合成发送", null);
            var permission = await Database.RequestRuntimeDeliveryAsync("room", new(1, 1, 0), 0, 1,
                MessageSources.Proactive, "result", [message], Token);
            Assert.True(permission.Approved);
            await RunAsync("""
                INSERT INTO narrative_entries VALUES('result','instance','room','batch-result','她说合成发送','[]',1,'','',1,0,0,1,'synthetic-result','writer','2026-11-11T00:00:00Z','proposal-result',1);
                INSERT INTO narrative_outbox VALUES('result','action',0,'instance','room',0,'合成发送',NULL,0,NULL,NULL);
                UPDATE narrative_intent_execution SET state='prepared',result_commit_id='result' WHERE intent_id=$id;
                """, ("$id", intent.Id));
            return (await Store.DeliverRuntimeSegmentAsync(Database, permission, 0, message, Token))!.Value;
        }

        public async Task RestartAsync()
        {
            Store.Dispose();
            Database = new(Path);
            await Database.InitializeAsync(Token);
            Store = new(Path);
            await Store.InitializeAsync(Token);
            await Store.RecoverScheduledAsync(Token);
        }

        public async Task RunAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new SqliteConnection($"Data Source={Path};Pooling=False");
            await connection.OpenAsync(Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys=ON;" + sql;
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            await command.ExecuteNonQueryAsync(Token);
        }

        public async Task<long> CountAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Path};Pooling=False");
            await connection.OpenAsync(Token);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync(Token));
        }

        public ValueTask DisposeAsync()
        {
            Store?.Dispose();
            SqliteTestPools.Clear(Path);
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
