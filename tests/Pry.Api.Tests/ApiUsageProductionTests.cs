using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Models;
using Pry.Core.Inference;
using Xunit;
using Fixture = Pry.Api.Tests.NarrativeIntentProductionTests.Fixture;

namespace Pry.Api.Tests;

public sealed class ApiUsageProductionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static async Task<ApiUsageResponse> Usage(Fixture f, string model = "intent-test") =>
        (await f.Http.GetFromJsonAsync<ApiUsageResponse>($"api/v1/models/{model}/api-usage", Token))!;

    [Fact]
    public async Task Legacy_send_permission_and_a_real_registered_intent_do_not_grant_background_api_permission()
    {
        await using var f = await Fixture.CreateAsync(allowApi: false);
        var before = await Usage(f);
        Assert.False(before.Policy.AllowBackgroundCalls); Assert.Equal(3, before.Policy.DailyBackgroundLimit);
        Assert.Equal(1, before.ForegroundCalls); Assert.Equal(0, before.BackgroundCalls);
        Assert.Equal(1, before.UnknownUsageCalls); Assert.Null(Assert.Single(before.RecentCalls).TotalTokens);
        await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "default-api-denial"));
        await f.PrimeIdleAsync(); await f.Service.RunOnceAsync(Token);
        Assert.Equal("pending", Assert.Single(await f.ListAsync()).State);
        Assert.Equal("api_background_disabled", Assert.Single(await f.ListAsync()).Reason);
        Assert.Equal(0, f.DueCalls); Assert.Equal(0, await f.ProactiveCountAsync());
        Assert.Equal(0, (await Usage(f)).BackgroundCalls);
        Assert.Equal(0, await f.ScalarAsync("SELECT count(*) FROM narrative_intent_execution WHERE started_at IS NOT NULL"));
    }

    [Fact]
    public async Task Real_host_provider_usage_tail_is_persisted_and_reported_separately_from_unknown_seed_usage()
    {
        await using var f = await Fixture.CreateAsync();
        f.ReportedUsage = new(11, 4, 15);
        await SubmitAndWait(f, "请继续聊合成画具。");
        var usage = await Usage(f);
        Assert.Equal(2, usage.ForegroundCalls); Assert.Equal(0, usage.BackgroundCalls);
        Assert.Equal(2, usage.DeliveredMessages); Assert.Equal(1, usage.UnknownUsageCalls);
        Assert.Equal(11, usage.KnownPromptTokens); Assert.Equal(4, usage.KnownCompletionTokens); Assert.Equal(15, usage.KnownTotalTokens);
        var known = Assert.Single(usage.RecentCalls, x => x.UsageStatus == "provider");
        Assert.Equal("foreground_chat", known.Purpose); Assert.Equal(15, known.TotalTokens);
        Assert.True(known.Delivered); Assert.NotNull(known.CompletedAtUtc);
        Assert.Null(Assert.Single(usage.RecentCalls, x => x.UsageStatus == "unknown").TotalTokens);
    }

    [Theory]
    [InlineData("immediate", "sent", 1)] [InlineData("silence", "silent", 0)]
    public async Task Authorized_due_generation_counts_once_and_only_actual_delivery_is_marked(string mode, string outcome, int delivered)
    {
        await using var f = await Fixture.CreateAsync();
        f.DueMode = mode; f.ReportedUsage = new(7, 2, 9);
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "usage-due"));
        await f.PrimeIdleAsync(); await f.Service.RunOnceAsync(Token);
        await f.WaitForOutcomeAsync(intent.Id, outcome);
        var usage = await Usage(f); var call = Assert.Single(usage.RecentCalls, x => x.Purpose == "background_followup");
        Assert.Equal(1, f.DueCalls); Assert.Equal(1, usage.BackgroundCalls); Assert.Equal(2, usage.BackgroundRemaining);
        Assert.Equal(9, call.TotalTokens); Assert.Equal("provider", call.UsageStatus);
        Assert.Equal(delivered == 1, call.Delivered); Assert.Equal(1 + delivered, usage.DeliveredMessages);
        await f.Service.RunOnceAsync(Token); Assert.Equal(1, (await Usage(f)).BackgroundCalls);
    }

    [Fact]
    public async Task Http_policy_compare_and_set_and_validation_do_not_replace_the_current_policy()
    {
        await using var f = await Fixture.CreateAsync();
        var current = (await Usage(f)).Policy;
        using var stale = await f.Http.PutAsJsonAsync("api/v1/models/intent-test/api-call-policy", new SaveApiCallPolicyRequest(current.Revision - 1, false, 1), Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var invalid = await f.Http.PutAsJsonAsync("api/v1/models/intent-test/api-call-policy", new SaveApiCallPolicyRequest(current.Revision, true, 101), Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(current, (await Usage(f)).Policy);
    }

    [Fact]
    public async Task Global_acceptance_cap_reports_its_own_error_before_a_further_background_http_request()
    {
        // The actual seed HTTP request consumes the one-call acceptance allowance.
        // Invoke the same registered production wrapper with an explicit background
        // identity so its refusal code is observable, rather than a scheduler catch.
        await using var f = await Fixture.CreateAsync(acceptanceLimit: 1);
        Assert.Equal(1, (await Usage(f)).ForegroundCalls);
        var runtime = f.App.Services.GetRequiredService<BackendRuntime>();
        var tracker = f.App.Services.GetRequiredService<ModelCallTracker>();
        using var invocation = tracker.Begin(new(f.CharacterId, f.Room, "background_followup", 77, 88));
        var model = runtime.LoadedComponents!.Router.TextModel;
        var error = await Assert.ThrowsAsync<ModelProviderException>(async () =>
        {
            await foreach (var _ in model.StreamAsync("synthetic", [new ChatMessage(0, f.Room, ChatRole.User,
                "No new user input; synthetic background boundary.", f.Clock.GetUtcNow())], null, cancellationToken: Token)) { }
        });
        Assert.Equal("api_acceptance_limit", error.Code);
        Assert.Equal(0, f.DueCalls); Assert.Equal(0, (await Usage(f)).BackgroundCalls);
        Assert.True((await Usage(f)).Policy.AllowBackgroundCalls);
    }

    [Theory]
    [InlineData("permission_off_on")] [InlineData("source_deleted")] [InlineData("foreground")]
    public async Task Inflight_invalidation_prevents_late_delivery_without_refunding_or_claiming_zero_usage(string invalidation)
    {
        await using var f = await Fixture.CreateAsync(); f.BlockDue = true;
        await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "usage-inflight"));
        await f.PrimeIdleAsync(); var run = f.Service.RunOnceAsync(Token);
        await f.DueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        if (invalidation == "permission_off_on")
        { await f.SaveApiPolicyAsync(false); await f.SaveApiPolicyAsync(true); }
        else if (invalidation == "source_deleted")
        {
            using var deleted = await f.Http.DeleteAsync($"api/v1/conversations/{f.Room}/messages/{f.SourceId}", Token);
            Assert.True(deleted.IsSuccessStatusCode);
        }
        else
        {
            using var submitted = await f.Http.PostAsJsonAsync($"api/v1/conversations/{f.Room}/turns",
                new SubmitTurnRequest("我回来了，请先处理现在的合成问题。", Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        }
        f.ReleaseDue.TrySetResult(); await run.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await f.DueHandlerFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var usage = await Usage(f); var call = Assert.Single(usage.RecentCalls, x => x.Purpose == "background_followup");
        Assert.Equal(1, usage.BackgroundCalls); Assert.Equal(2, usage.BackgroundRemaining);
        Assert.Equal("cancelled", call.Outcome); Assert.Equal("unknown", call.UsageStatus);
        Assert.Null(call.PromptTokens); Assert.Null(call.CompletionTokens); Assert.Null(call.TotalTokens); Assert.False(call.Delivered);
        Assert.Equal(0, await f.ProactiveCountAsync());
        // The new foreground reply may legitimately be pending; only the invalidated
        // background call's outbox must be empty, not every unrelated turn's output.
        Assert.Equal(0, await f.ScalarAsync("SELECT count(*) FROM narrative_outbox o JOIN api_model_calls c ON c.commit_id=o.commit_id WHERE o.state=0 AND c.purpose='background_followup'"));
        if (invalidation == "foreground")
            await f.WaitUntilAsync(async () => (await f.Database.GetRecentMessagesAsync(f.Room, 30, Token)).Count(x => x.Role == ChatRole.Assistant) == 2, "foreground recovery");
    }

    [Fact]
    public async Task Permission_revoked_after_prepare_stays_invalid_after_reenable_before_actual_delivery()
    {
        await using var f = await Fixture.CreateAsync(typingDelayMs: 2500);
        f.ReportedUsage = new(5, 3, 8);
        await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "prepared-api-permission"));
        await f.PrimeIdleAsync(); var run = f.Service.RunOnceAsync(Token);
        await f.WaitUntilAsync(async () => await f.ScalarAsync("SELECT count(*) FROM narrative_outbox o JOIN api_model_calls c ON c.commit_id=o.commit_id WHERE o.state=0 AND c.purpose='background_followup'") == 1,
            "background prepare before actual delivery");
        Assert.Equal(0, await f.ProactiveCountAsync());
        await f.SaveApiPolicyAsync(false); await f.SaveApiPolicyAsync(true);
        await run.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(0, await f.ProactiveCountAsync());
        var usage = await Usage(f); var call = Assert.Single(usage.RecentCalls, x => x.Purpose == "background_followup");
        Assert.Equal(1, usage.BackgroundCalls); Assert.False(call.Delivered);
        Assert.Equal("cancelled", call.Outcome);
        Assert.Equal("provider", call.UsageStatus); Assert.Equal(8, call.TotalTokens);
        Assert.Equal("cancelled", Assert.Single(await f.ListAsync()).State);
    }

    [Fact]
    public async Task Invalid_narration_still_consumes_the_background_attempt_and_preserves_provider_usage()
    {
        await using var f = await Fixture.CreateAsync(); await f.SaveApiPolicyAsync(true, 1);
        f.DueMode = "invalid-mode"; f.ReportedUsage = new(4, 2, 6);
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "invalid-narrator-usage"));
        await f.PrimeIdleAsync(); await f.Service.RunOnceAsync(Token); await f.WaitForOutcomeAsync(intent.Id, "failed");
        var usage = await Usage(f); var call = Assert.Single(usage.RecentCalls, x => x.Purpose == "background_followup");
        Assert.Equal("rejected", call.Outcome); Assert.Equal("provider", call.UsageStatus); Assert.Equal(6, call.TotalTokens);
        Assert.False(call.Delivered); Assert.Equal(1, usage.BackgroundCalls); Assert.Equal(0, usage.BackgroundRemaining);
        Assert.Equal(0, await f.ProactiveCountAsync());
        await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "blocked-after-invalid")); await f.PrimeIdleAsync();
        await f.Service.RunOnceAsync(Token); Assert.Equal(1, f.DueCalls);
        Assert.Contains(await f.ListAsync(), row => row.Reason == "api_background_limit");
    }

    [Fact]
    public async Task Http_model_change_cancels_the_old_due_call_and_preserves_each_actual_model_account()
    {
        await using var f = await Fixture.CreateAsync(); await f.AddSecondTextModelAsync(); f.BlockDue = true;
        await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "model-change")); await f.PrimeIdleAsync();
        var run = f.Service.RunOnceAsync(Token); await f.DueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var selected = await f.Http.PutAsJsonAsync("api/v1/models/selection", new UpdateModelSelectionRequest("intent-other", null, null, null), Token);
        Assert.True(selected.IsSuccessStatusCode, await selected.Content.ReadAsStringAsync(Token));
        f.ReleaseDue.TrySetResult(); await run.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await f.DueHandlerFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(0, await f.ProactiveCountAsync());
        var old = await Usage(f); var cancelled = Assert.Single(old.RecentCalls, x => x.Purpose == "background_followup");
        Assert.Equal("cancelled", cancelled.Outcome); Assert.Equal("unknown", cancelled.UsageStatus); Assert.Null(cancelled.TotalTokens);
        Assert.Equal(1, old.BackgroundCalls); Assert.Equal(0, (await Usage(f, "intent-other")).BackgroundCalls);
        await SubmitAndWait(f, "请回答现在的新模型合成问题。");
        var current = await Usage(f, "intent-other");
        Assert.Equal(1, current.ForegroundCalls); Assert.True(Assert.Single(current.RecentCalls).Delivered);
        Assert.Equal(old.BackgroundCalls, (await Usage(f)).BackgroundCalls);
        Assert.Equal(old.ForegroundCalls, (await Usage(f)).ForegroundCalls);
    }

    [Fact]
    public async Task Delete_chat_and_restart_do_not_refund_a_successful_background_call()
    {
        await using var f = await Fixture.CreateAsync(); await f.SaveApiPolicyAsync(true, 1);
        f.ReportedUsage = new(5, 3, 8);
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "delete-usage"));
        await f.PrimeIdleAsync(); await f.Service.RunOnceAsync(Token); await f.WaitForOutcomeAsync(intent.Id, "sent");
        var before = await Usage(f); Assert.Equal(1, before.BackgroundCalls); Assert.Equal(0, before.BackgroundRemaining);
        var deliveredBefore = Assert.Single(before.RecentCalls, x => x.Purpose == "background_followup");
        Assert.Equal("delivered", deliveredBefore.Outcome); Assert.True(deliveredBefore.Delivered);
        Assert.Equal("provider", deliveredBefore.UsageStatus); Assert.Equal(8, deliveredBefore.TotalTokens);
        using var deleted = await f.Http.DeleteAsync($"api/v1/conversations/{f.Room}", Token);
        Assert.True(deleted.IsSuccessStatusCode);
        await f.RestartBackendAsync(); var after = await Usage(f);
        Assert.Equal(1, after.BackgroundCalls); Assert.Equal(0, after.BackgroundRemaining);
        var deliveredAfter = Assert.Single(after.RecentCalls, x => x.Purpose == "background_followup");
        Assert.True(deliveredAfter.Delivered); Assert.Equal("delivered", deliveredAfter.Outcome);
        Assert.Equal("provider", deliveredAfter.UsageStatus); Assert.Equal(8, deliveredAfter.TotalTokens);
        Assert.Equal(before.KnownTotalTokens, after.KnownTotalTokens); Assert.Equal(before.UnknownUsageCalls, after.UnknownUsageCalls);
    }

    [Fact]
    public async Task Remote_embedding_without_permission_has_zero_outbound_calls_then_records_its_own_usage_when_authorized()
    {
        await using var f = await Fixture.CreateAsync(); await f.ConfigureEmbeddingAsync();
        using var memory = await f.Http.PostAsJsonAsync("api/v1/memories", new CreateMemoryRequest(f.CharacterId, "preference", "用户喜欢合成水果", "", .8), Token);
        Assert.Equal(HttpStatusCode.Created, memory.StatusCode);
        using var denied = await f.Http.PostAsync("api/v1/memory/embedding/reindex", null, Token);
        Assert.True(denied.IsSuccessStatusCode);
        await f.WaitUntilAsync(async () => (await f.Http.GetFromJsonAsync<EmbeddingStatusResponse>("api/v1/memory/embedding", Token))!.State == "degraded", "embedding denied");
        var status = (await f.Http.GetFromJsonAsync<EmbeddingStatusResponse>("api/v1/memory/embedding", Token))!;
        Assert.Equal("api_background_disabled", status.ErrorCode); Assert.Equal(0, Volatile.Read(ref f.EmbeddingCalls));
        Assert.Equal(0, (await Usage(f, "embedding-test")).BackgroundCalls);
        await f.SaveApiPolicyAsync(true, 1, "embedding-test");
        using var allowed = await f.Http.PostAsync("api/v1/memory/embedding/reindex", null, Token);
        Assert.True(allowed.IsSuccessStatusCode);
        await f.WaitUntilAsync(async () => (await Usage(f, "embedding-test")).RecentCalls.Any(x => x.CompletedAtUtc is not null), "embedding call completed");
        var usage = await Usage(f, "embedding-test"); Assert.Equal(1, Volatile.Read(ref f.EmbeddingCalls));
        Assert.Equal(1, usage.BackgroundCalls); Assert.Equal(0, usage.BackgroundRemaining); Assert.Equal(3, usage.KnownTotalTokens);
        var call = Assert.Single(usage.RecentCalls); Assert.Equal("background_embedding", call.Purpose); Assert.Equal("provider", call.UsageStatus);
        Assert.False(call.Delivered); Assert.Equal(0, (await Usage(f)).BackgroundCalls);
    }

    private static async Task SubmitAndWait(Fixture f, string text)
    {
        var before = (await f.Database.GetRecentMessagesAsync(f.Room, 40, Token)).Count(x => x.Role == ChatRole.Assistant);
        using var response = await f.Http.PostAsJsonAsync($"api/v1/conversations/{f.Room}/turns", new SubmitTurnRequest(text, Immediate: true), Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await f.WaitUntilAsync(async () => (await f.Database.GetRecentMessagesAsync(f.Room, 40, Token)).Count(x => x.Role == ChatRole.Assistant) == before + 1, "new host delivery");
    }
}
