using Microsoft.Data.Sqlite;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Core.Tests;

public sealed class NarrativeBackgroundBudgetBoundaryTests : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-rel02-budget-" + Guid.NewGuid().ToString("N"));
    private string PathToDb => Path.Combine(_root, "memory.db");
    private MemoryDatabase _db = null!;
    private static readonly DateTimeOffset Day = new(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
    public async ValueTask InitializeAsync() { _db = new(PathToDb, pooling: false); await _db.InitializeAsync(Token); }
    public ValueTask DisposeAsync() { SqliteTestPools.Clear(PathToDb); Directory.Delete(_root, true); return ValueTask.CompletedTask; }
    private Task<long?> Begin(string id, string purpose, string room = "room", string character = "character", string model = "model", DateTimeOffset? at = null) =>
        _db.TryBeginApiCallAsync(id, model, "synthetic", new(character, room, purpose, 1, 1), at ?? Day.AddHours(1), token: Token);
    private async Task Allow(int limit, string model = "model") => Assert.NotNull(await _db.SaveApiCallPolicyAsync(model, 0, true, limit, Token));

    [Theory]
    [InlineData(ApiCallPurposes.BackgroundFollowup)]
    [InlineData(ApiCallPurposes.BackgroundIntent)] [InlineData(ApiCallPurposes.BackgroundScene)]
    public async Task Every_proactive_background_kind_requires_its_own_explicit_model_permission(string purpose)
    {
        Assert.Null(await Begin("denied", purpose));
        var usage = await _db.GetApiUsageAsync("model", Day, Day.AddDays(1), Token);
        Assert.Equal(0, usage.BackgroundCalls); Assert.Empty(usage.RecentCalls);
    }

    [Fact]
    public async Task Proactive_background_purposes_share_one_atomic_model_cap_while_embedding_remains_independent()
    {
        await Allow(2);
        var purposes = new[] { ApiCallPurposes.BackgroundFollowup, ApiCallPurposes.BackgroundIntent, ApiCallPurposes.BackgroundScene };
        var results = await Task.WhenAll(purposes.Select((purpose, index) => Begin("call-" + index, purpose, "room-" + index, "character-" + index)));
        Assert.Equal(2, results.Count(x => x.HasValue)); Assert.Single(results, x => x is null);
        Assert.Null(await Begin("over", ApiCallPurposes.BackgroundScene, "new-room", "new-character"));
        // Explicit user-configured embedding stays unblocked by proactive caps while still recorded in the ledger.
        Assert.NotNull(await Begin("embed", ApiCallPurposes.BackgroundEmbedding, "room-e", "character-e"));
        var usage = await _db.GetApiUsageAsync("model", Day, Day.AddDays(1), Token);
        Assert.Equal(3, usage.BackgroundCalls); Assert.Equal(0, usage.ForegroundCalls);
        Assert.Equal(3, usage.UnknownUsageCalls); Assert.All(usage.RecentCalls, x => Assert.Null(x.TotalTokens));
    }

    [Fact]
    public async Task UTC_reset_is_shared_while_distinct_model_configurations_have_distinct_caps()
    {
        await Allow(1); await Allow(1, "other-model");
        var beforeMidnight = Day.AddDays(1).AddSeconds(-1);
        Assert.NotNull(await Begin("first", ApiCallPurposes.BackgroundIntent, at: beforeMidnight));
        Assert.Null(await Begin("same-instant-different-offset", ApiCallPurposes.BackgroundScene, at: beforeMidnight.ToOffset(TimeSpan.FromHours(8))));
        Assert.NotNull(await Begin("other-model", ApiCallPurposes.BackgroundScene, model: "other-model", at: beforeMidnight));
        Assert.NotNull(await Begin("next-utc-day", ApiCallPurposes.BackgroundEmbedding, at: beforeMidnight.AddSeconds(1)));
    }

    [Theory]
    [InlineData("foreground_narrative")] [InlineData("background_unknown")] [InlineData("foreground_scene")]
    public async Task Invented_purpose_cannot_masquerade_as_unlimited_foreground(string purpose)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Begin("unknown", purpose));
        var usage = await _db.GetApiUsageAsync("model", Day, Day.AddDays(1), Token);
        Assert.Equal(0, usage.ForegroundCalls); Assert.Equal(0, usage.BackgroundCalls); Assert.Empty(usage.RecentCalls);
    }

    [Fact]
    public async Task Cancelled_unknown_and_restart_keep_attempts_without_fabricated_zero_usage()
    {
        await Allow(1); Assert.NotNull(await Begin("cancelled", ApiCallPurposes.BackgroundScene));
        await _db.FinishApiCallAsync("cancelled", "cancelled", "cancelled_usage_may_be_unknown", null, Day.AddHours(2), Token);
        _db = new(PathToDb, pooling: false); await _db.InitializeAsync(Token); await _db.RecoverApiCallsAsync(Day.AddHours(3), Token);
        Assert.Null(await Begin("no-refund", ApiCallPurposes.BackgroundFollowup));
        var usage = await _db.GetApiUsageAsync("model", Day, Day.AddDays(1), Token);
        Assert.Equal(1, usage.BackgroundCalls); Assert.Equal(1, usage.UnknownUsageCalls); Assert.Equal(0, usage.DeliveredMessages);
        var call = Assert.Single(usage.RecentCalls); Assert.Null(call.PromptTokens); Assert.Null(call.CompletionTokens); Assert.Null(call.TotalTokens);
        Assert.Equal("cancelled", call.Outcome);
    }
}
