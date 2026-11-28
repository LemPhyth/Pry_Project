using Microsoft.Data.Sqlite;
using Pry.Core.Backup;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Core.Tests;

// Synthetic SQLite/backup integration only. Direct delivery marker below is a ledger fixture,
// never evidence of an actual model call, production delivery or application acceptance.
public sealed class NarrativePrivacyRestoreUsageRegressionTests
{
    [Fact]
    public async Task A_backup_taken_before_provider_completion_must_not_erase_later_known_usage_or_delivery_on_privacy_restore()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "qa-usage-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data"); var restored = Path.Combine(root, "restored");
        Directory.CreateDirectory(data); var path = Path.Combine(data, "memory.db");
        Exception? primaryFailure = null;
        try
        {
            var database = new MemoryDatabase(path); await database.InitializeAsync(token);
            var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
            var periodStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            await database.SaveApiCallPolicyAsync("model", 0, true, 3, token);
            Assert.NotNull(await database.TryBeginApiCallAsync("same-call", "model", "synthetic",
                new ApiCallIdentity("role", "room", "foreground_chat", 1, 1), now, token: token));
            var backup = await new DataBackupService().CreateBackupAsync(data, Path.Combine(root, "backups"), token);
            // This completion and actual-ledger marker occur after the backup captured started/unknown.
            await database.FinishApiCallAsync("same-call", "response_completed", null, new ChatUsageReport(8, 5, 13), now.AddSeconds(1), token);
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync(token); await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE api_model_calls SET delivered_message_id=42,outcome='delivered' WHERE id='same-call'";
                Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
            }
            Assert.NotNull(await database.TryBeginApiCallAsync("later-unknown", "model", "synthetic",
                new ApiCallIdentity("role", "room", "background_embedding", 2, 1), now.AddSeconds(2), token: token));
            await database.FinishApiCallAsync("later-unknown", "cancelled", null, null, now.AddSeconds(3), token);
            var before = await database.GetApiUsageAsync("model", periodStart, periodStart.AddDays(1), token);
            Assert.Equal(13, before.KnownTotalTokens); Assert.Equal(1, before.DeliveredMessages);
            var result = await new DataRestoreService().RestoreWithCurrentPrivacyAsync(backup.BundlePath, restored, path, token);
            Assert.True(result.LaterPrivacyApplied);
            var targetPath = Path.Combine(restored, "memory.db"); var target = new MemoryDatabase(targetPath);
            var after = await target.GetApiUsageAsync("model", periodStart, periodStart.AddDays(1), token);
            Assert.Equal(before.ForegroundCalls, after.ForegroundCalls); Assert.Equal(before.BackgroundCalls, after.BackgroundCalls);
            Assert.Equal(before.KnownPromptTokens, after.KnownPromptTokens); Assert.Equal(before.KnownCompletionTokens, after.KnownCompletionTokens);
            Assert.Equal(before.KnownTotalTokens, after.KnownTotalTokens); Assert.Equal(before.UnknownUsageCalls, after.UnknownUsageCalls);
            Assert.Equal(before.DeliveredMessages, after.DeliveredMessages);
            var retained = Assert.Single(after.RecentCalls, x => x.Id == "same-call");
            Assert.Equal("provider", retained.UsageStatus); Assert.Equal("delivered", retained.Outcome); Assert.True(retained.Delivered);
            Assert.False((await target.GetApiCallPolicyAsync("model", token)).AllowBackgroundCalls);
            Assert.True((await database.GetApiCallPolicyAsync("model", token)).AllowBackgroundCalls); // current source is read-only
        }
        catch (Exception error) { primaryFailure = error; throw; }
        finally
        {
            SqliteTestPools.Clear(path); SqliteTestPools.Clear(Path.Combine(restored, "memory.db"));
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (IOException cleanup) when (primaryFailure is not null)
            { TestContext.Current.TestOutputHelper?.WriteLine($"Secondary cleanup failure for synthetic {root}: {cleanup.Message}"); }
        }
    }
}
