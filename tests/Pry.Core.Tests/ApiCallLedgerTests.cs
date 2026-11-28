using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Core.Tests;

public sealed class ApiCallLedgerTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-api-ledger-" + Guid.NewGuid().ToString("N"));
    private string PathToDb => Path.Combine(_root, "memory.db");
    private MemoryDatabase _db = null!;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day = new(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
    private static ApiCallIdentity Identity(string purpose = "background_followup", string room = "synthetic-room") => new("pry", room, purpose, 1, 1);
    public async ValueTask InitializeAsync() { _db = new(PathToDb); await _db.InitializeAsync(Token); }
    public ValueTask DisposeAsync() { SqliteTestPools.Clear(PathToDb); Directory.Delete(_root, true); return ValueTask.CompletedTask; }
    private Task<long?> Begin(string id, string purpose = "background_followup", string model = "api-a", DateTimeOffset? now = null,
        int limit = 0) => _db.TryBeginApiCallAsync(id, model, "synthetic-provider-name", Identity(purpose), now ?? Now, limit, Token);
    private Task<ApiUsageSnapshot> Usage(string model = "api-a", DateTimeOffset? day = null) =>
        _db.GetApiUsageAsync(model, day ?? Day, (day ?? Day).AddDays(1), Token);
    private async Task<ApiCallPolicy> Allow(int limit = 3, string model = "api-a") =>
        Assert.IsType<ApiCallPolicy>(await _db.SaveApiCallPolicyAsync(model, 0, true, limit, Token));

    [Fact]
    public async Task Default_denial_does_not_reserve_proactive_calls_while_foreground_and_explicit_embedding_work()
    {
        var policy = await _db.GetApiCallPolicyAsync("api-a", Token);
        Assert.False(policy.AllowBackgroundCalls); Assert.Equal(50, policy.DailyBackgroundLimit); Assert.Equal(0, policy.Revision);
        Assert.Null(await Begin("blocked-followup"));
        Assert.Equal(0L, await Begin("allowed-embedding", "background_embedding"));
        Assert.Equal(0L, await Begin("foreground", "foreground_chat"));
        var usage = await Usage();
        Assert.Equal(1, usage.BackgroundCalls); Assert.Equal(1, usage.ForegroundCalls);
        Assert.Equal(2, usage.RecentCalls.Count);
        Assert.All(usage.RecentCalls, call =>
        {
            Assert.Equal("unknown", call.UsageStatus);
            Assert.Null(call.TotalTokens);
            Assert.False(call.Delivered);
        });
    }

    [Fact]
    public async Task Policy_compare_and_set_rejects_stale_or_uncreated_versions()
    {
        Assert.Null(await _db.SaveApiCallPolicyAsync("absent", 4, true, 1, Token));
        var first = await Allow(2); Assert.Equal(1, first.Revision);
        Assert.Null(await _db.SaveApiCallPolicyAsync("api-a", 0, false, 99, Token));
        Assert.Equal(first, await _db.GetApiCallPolicyAsync("api-a", Token));
        var second = Assert.IsType<ApiCallPolicy>(await _db.SaveApiCallPolicyAsync("api-a", 1, false, 2, Token));
        Assert.Equal(2, second.Revision); Assert.False(second.AllowBackgroundCalls);
    }

    [Theory]
    [InlineData(-1, 3)] [InlineData(0, 0)] [InlineData(0, 1001)]
    public async Task Invalid_policy_values_do_not_write(long expected, int limit)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _db.SaveApiCallPolicyAsync("api-a", expected, true, limit, Token));
        Assert.Equal(0, (await _db.GetApiCallPolicyAsync("api-a", Token)).Revision);
    }

    [Fact]
    public async Task Independent_connections_competing_for_the_last_shared_background_slot_reserve_only_one()
    {
        await Allow(1);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 16).Select(index => Task.Run(async () =>
        {
            await start.Task;
            return await new MemoryDatabase(PathToDb).TryBeginApiCallAsync("parallel-" + index, "api-a", "provider-a",
                Identity(index % 2 == 0 ? "background_followup" : "background_intent"), Now, token: Token);
        }, Token)).ToArray();
        start.SetResult(); var results = await Task.WhenAll(attempts);
        Assert.Single(results, value => value is not null);
        Assert.Equal(1, (await Usage()).BackgroundCalls);
        Assert.Null(await Begin("exhausted-after-contention"));
    }

    [Fact]
    public async Task Failed_unknown_and_silent_provider_responses_consume_attempts_without_claiming_delivery()
    {
        await Allow(2);
        Assert.NotNull(await Begin("failure"));
        await _db.FinishApiCallAsync("failure", "failed", "synthetic_failure", null, Now, Token);
        Assert.NotNull(await Begin("silent", "background_intent"));
        await _db.FinishApiCallAsync("silent", "response_completed", null, new(7, 2, 9), Now, Token);
        Assert.Null(await Begin("over-limit"));
        var usage = await Usage(); Assert.Equal(2, usage.BackgroundCalls); Assert.Equal(0, usage.DeliveredMessages);
        Assert.Equal(1, usage.UnknownUsageCalls); Assert.Equal(9, usage.KnownTotalTokens);
        Assert.All(usage.RecentCalls, row => Assert.False(row.Delivered));
        Assert.Null(usage.RecentCalls.Single(row => row.Id == "failure").TotalTokens);
    }

    [Fact]
    public async Task Utc_day_boundary_and_model_accounts_preserve_previous_calls()
    {
        await Allow(1); await Allow(1, "api-b");
        // These two offsets describe the same final UTC instant of the previous day.
        var previous = new DateTimeOffset(2026, 11, 18, 7, 59, 59, TimeSpan.FromHours(8));
        Assert.NotNull(await Begin("previous", now: previous));
        Assert.Null(await Begin("same-day-other-offset", now: previous.ToOffset(TimeSpan.FromHours(-5))));
        Assert.NotNull(await Begin("next-day", now: previous.AddSeconds(1)));
        Assert.NotNull(await Begin("other-model", model: "api-b", now: previous));
        Assert.Equal(1, (await Usage()).BackgroundCalls);
        Assert.Equal(1, (await Usage("api-a", Day.AddDays(1))).BackgroundCalls);
        Assert.Equal(1, (await Usage("api-b")).BackgroundCalls);
        Assert.Null(await Begin("returning-to-api-a"));
    }

    [Fact]
    public async Task Restart_and_chat_deletion_preserve_unknown_usage_and_exhausted_budget()
    {
        await _db.EnsureConversationAsync("synthetic-room", "pry", Token);
        await Allow(1); Assert.NotNull(await Begin("interrupted"));
        var reopened = new MemoryDatabase(PathToDb); await reopened.InitializeAsync(Token);
        await reopened.RecoverApiCallsAsync(Now.AddMinutes(1), Token);
        await reopened.DeleteConversationAsync("synthetic-room", Token);
        var usage = await reopened.GetApiUsageAsync("api-a", Day, Day.AddDays(1), Token);
        var call = Assert.Single(usage.RecentCalls);
        Assert.Equal("interrupted", call.Outcome); Assert.Equal("host_restarted", call.ErrorCode);
        Assert.Equal("unknown", call.UsageStatus); Assert.Null(call.TotalTokens);
        Assert.Equal(1, usage.BackgroundCalls); Assert.Null(await Begin("no-refund"));
    }

    [Fact]
    public async Task Provider_usage_and_terminal_outcome_are_idempotent_including_explicit_zero()
    {
        await Begin("known", "foreground_chat");
        await _db.FinishApiCallAsync("known", "response_completed", null, new(11, 4, 15), Now, Token);
        await _db.FinishApiCallAsync("known", "cancelled", "late", null, Now.AddSeconds(1), Token);
        await _db.SetApiCallValidationAsync("known", "rejected", "synthetic_binding", Token);
        await _db.RecoverApiCallsAsync(Now.AddSeconds(2), Token);
        await Begin("zero", "foreground_chat");
        await _db.FinishApiCallAsync("zero", "response_completed", null, new(0, 0, 0), Now, Token);
        var usage = await Usage(); Assert.Equal(15, usage.KnownTotalTokens); Assert.Equal(0, usage.UnknownUsageCalls);
        var known = usage.RecentCalls.Single(x => x.Id == "known");
        Assert.Equal("rejected", known.Outcome); Assert.Equal("provider", known.UsageStatus); Assert.Equal(15, known.TotalTokens);
        Assert.Equal("provider", usage.RecentCalls.Single(x => x.Id == "zero").UsageStatus);
    }

    [Fact]
    public async Task Turning_permission_off_then_on_does_not_restore_the_old_commit_qualification()
    {
        await Allow(); await Begin("old"); Assert.True(await CanCommit("old"));
        await _db.SaveApiCallPolicyAsync("api-a", 1, false, 3, Token); Assert.False(await CanCommit("old"));
        await _db.SaveApiCallPolicyAsync("api-a", 2, true, 3, Token); Assert.False(await CanCommit("old"));
        await Begin("fresh"); Assert.True(await CanCommit("fresh"));
        Assert.Equal(2, (await Usage()).BackgroundCalls);
    }

    [Fact]
    public async Task Acceptance_limit_is_shared_across_models_and_failed_calls()
    {
        Assert.NotNull(await Begin("first", "foreground_chat", limit: 2));
        await _db.FinishApiCallAsync("first", "failed", "synthetic", null, Now, Token);
        Assert.NotNull(await Begin("second", "foreground_other", "api-b", limit: 2));
        Assert.Null(await Begin("third", "foreground_chat", limit: 2));
        Assert.Equal(1, (await Usage()).ForegroundCalls); Assert.Equal(1, (await Usage("api-b")).ForegroundCalls);
    }

    [Fact]
    public async Task Restart_recovery_finishes_an_accepted_unsent_call_without_rewriting_delivered_usage()
    {
        await Allow();
        await Begin("prepared-before-crash");
        await _db.FinishApiCallAsync("prepared-before-crash", "response_completed", null, new(5, 3, 8), Now, Token);
        await _db.SetApiCallValidationAsync("prepared-before-crash", "accepted", null, Token);
        await Begin("already-delivered");
        await _db.FinishApiCallAsync("already-delivered", "response_completed", null, new(7, 4, 11), Now, Token);
        await _db.SetApiCallValidationAsync("already-delivered", "delivered", null, Token);
        // Only construct the durable delivered receipt; this is a synthetic storage
        // recovery test, not a claim of killing an actual UI or backend process.
        await using (var connection = new SqliteConnection($"Data Source={PathToDb};Pooling=False"))
        {
            await connection.OpenAsync(Token); await using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE api_model_calls SET delivered_message_id=4242 WHERE id='already-delivered'";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(Token));
        }
        await new MemoryDatabase(PathToDb).RecoverApiCallsAsync(Now.AddMinutes(1), Token);
        var usage = await Usage();
        var interrupted = usage.RecentCalls.Single(row => row.Id == "prepared-before-crash");
        Assert.Equal("interrupted", interrupted.Outcome); Assert.Equal("host_restarted", interrupted.ErrorCode);
        Assert.False(interrupted.Delivered); Assert.Equal("provider", interrupted.UsageStatus); Assert.Equal(8, interrupted.TotalTokens);
        var delivered = usage.RecentCalls.Single(row => row.Id == "already-delivered");
        Assert.Equal("delivered", delivered.Outcome); Assert.True(delivered.Delivered);
        Assert.Equal("provider", delivered.UsageStatus); Assert.Equal(11, delivered.TotalTokens);
        Assert.Equal(2, usage.BackgroundCalls); Assert.Equal(19, usage.KnownTotalTokens); Assert.Equal(0, usage.UnknownUsageCalls);
    }

    private async Task<bool> CanCommit(string id)
    {
        await using var connection = new SqliteConnection($"Data Source={PathToDb};Pooling=False");
        await connection.OpenAsync(Token); using var transaction = connection.BeginTransaction();
        return await MemoryDatabase.ApiCallCanCommitAsync(connection, transaction, id, Token);
    }
}
