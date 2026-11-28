using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Runtime;
using Xunit;

namespace Pry.Core.Tests;

// Storage-level production transaction proof. This deliberately does not claim a scheduler/UI smoke test.
public sealed class LegacyProactiveMemoryFenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Proactive_final_transaction_rechecks_captured_memory_epoch_before_message_and_quota(bool forget)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "pry-proactive-memory-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "memory.db");
        try
        {
            var database = new MemoryDatabase(path);
            await database.InitializeAsync(token);
            await database.EnsureConversationAsync("room", "pry", token);
            var scope = MemoryScope.ForCharacter("pry");
            var fact = await database.LongTerm.SaveManualAsync(scope, "preference", "用户喜欢咖啡", "", .8, token: token);
            var captured = await database.LongTerm.RevisionAsync(scope, token);
            var now = DateTimeOffset.UtcNow;
            var stored = (await database.SaveProactivePolicyAsync(new("pry", "room", true,
                DailyLimit: 1, TimeZoneId: "UTC", QuietHoursEnabled: false), 0, token))!;
            var attempt = (await database.BeginProactiveAttemptAsync(stored, now, token))!;
            var conversationEpoch = await database.BumpRuntimeEpochAsync("room", token);
            RuntimePlannedMessage message = new(0, "想聊聊咖啡吗？", null);
            var permission = await database.RequestRuntimeDeliveryAsync("room", new(1, 1, conversationEpoch),
                conversationEpoch, 1, MessageSources.Proactive, attempt.Id, [message], token,
                scope, memoryRevision: captured);
            Assert.True(permission.Approved);
            if (forget) await database.LongTerm.DeleteAsync(scope, fact.Record.Id, token);
            var delivered = await database.CompleteProactiveAttemptAsync(attempt, message.Text!, now,
                token, permission, memoryRevision: captured);
            Assert.Equal(forget, delivered is null);
            Assert.Equal(forget ? 0 : 1, (await database.GetRecentMessagesAsync("room", 20, token)).Count);
            Assert.Equal(forget ? 0 : 1, (await database.GetProactiveHistoryAsync(stored.Policy, now, token)).SentToday);
            await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT state FROM planned_messages WHERE reply_plan_id=$plan";
            command.Parameters.AddWithValue("$plan", permission.PlanId);
            Assert.Equal(forget ? "pending" : "delivered", await command.ExecuteScalarAsync(token));
            Assert.Null(await database.CompleteProactiveAttemptAsync(attempt, "重复发送", now,
                token, permission, memoryRevision: captured));
            Assert.Equal(forget ? 0 : 1, (await database.GetProactiveHistoryAsync(stored.Policy, now, token)).SentToday);
        }
        finally
        {
            SqliteTestPools.Clear(path);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
