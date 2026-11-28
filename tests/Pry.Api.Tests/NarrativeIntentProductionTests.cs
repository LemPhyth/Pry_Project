using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pry.Api.Narrative;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class NarrativeIntentProductionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Real_http_registration_uses_a_completed_input_and_is_idempotent_without_accepting_foreign_sources()
    {
        await using var f = await Fixture.CreateAsync();
        var requested = f.ScheduleRequest(f.SourceId, "same-request");
        var first = await f.RegisterAsync(requested);
        var replay = await f.RegisterAsync(requested);
        Assert.Equal(first.Id, replay.Id);
        Assert.Equal(f.SourceId, first.SourceMessageId);
        Assert.Equal("pending", first.State);
        Assert.Single(await f.ListAsync());
        using var conflict = await f.Http.PostAsJsonAsync(f.IntentsUrl, requested with { DueAtUtc = requested.DueAtUtc.AddSeconds(1) }, Token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var history = await f.Database.GetRecentMessagesAsync(f.Room, 20, Token);
        var assistantId = Assert.Single(history, x => x.Role == ChatRole.Assistant).Id;
        using var invalidAssistant = await f.Http.PostAsJsonAsync(f.IntentsUrl, f.ScheduleRequest(assistantId, "assistant-is-not-source"), Token);
        Assert.Equal(HttpStatusCode.Conflict, invalidAssistant.StatusCode);
        using var created = await f.Http.PostAsJsonAsync("api/v1/conversations", new CreateConversationRequest(f.CharacterId), Token);
        var other = (await created.Content.ReadFromJsonAsync<ConversationRoom>(Token))!;
        using var foreign = await f.Http.PostAsJsonAsync($"api/v1/conversations/{other.Id}/narrative-intents", f.ScheduleRequest(f.SourceId, "foreign-source"), Token);
        Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        var afterDueRetry = await f.RegisterAsync(requested);
        Assert.Equal(first.Id, afterDueRetry.Id);
        Assert.Equal(0, f.DueCalls);
    }

    [Theory]
    [InlineData("immediate", "sent", 1)]
    [InlineData("silence", "silent", 0)]
    public async Task Due_evaluation_uses_the_same_narrator_and_commits_real_delivery_or_silence(string mode, string outcome, int messages)
    {
        await using var f = await Fixture.CreateAsync();
        f.DueMode = mode;
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "due-once"));
        await f.PrimeIdleAsync();
        await f.Service.RunOnceAsync(Token);
        var finished = await f.WaitForOutcomeAsync(intent.Id, outcome);
        Assert.Equal(1, f.DueCalls);
        Assert.Equal(messages, await f.ProactiveCountAsync());
        Assert.Contains("没有新的用户发言", Assert.Single(f.DueEvents), StringComparison.Ordinal);
        Assert.Contains(f.SourceId.ToString(), Assert.Single(f.DueEvents), StringComparison.Ordinal);
        Assert.DoesNotContain("[seq=", Assert.Single(f.DueEvents), StringComparison.Ordinal);
        Assert.Equal(messages == 0, finished.DeliveredMessageId is null);
        Assert.Equal(2, await f.ScalarAsync("SELECT story_version FROM character_instance"));
        Assert.Equal(1, await f.ScalarAsync("SELECT processed_through_seq FROM character_instance"));
        await f.Service.RunOnceAsync(Token);
        Assert.Equal(1, f.DueCalls);
        Assert.Equal(messages, await f.ProactiveCountAsync());
        Assert.Equal(messages, await f.ScalarAsync("SELECT count(*) FROM narrative_outbox o JOIN narrative_intent_execution x ON x.result_commit_id=o.commit_id WHERE o.state=1 AND o.delivered_message_id IS NOT NULL"));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("quiet")]
    public async Task Saved_policy_and_quiet_hours_block_due_model_calls_without_consuming_an_attempt(string block)
    {
        await using var f = await Fixture.CreateAsync();
        await f.SavePolicyAsync(enabled: block != "disabled", quiet: block == "quiet");
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "blocked"));
        await f.PrimeIdleAsync();
        await f.Service.RunOnceAsync(Token);
        var row = Assert.Single(await f.ListAsync());
        Assert.Equal(intent.Id, row.Id);
        Assert.Equal("pending", row.State);
        Assert.Equal(block == "quiet" ? "quiet_hours" : "disabled", row.Reason);
        Assert.Equal(0, f.DueCalls);
        Assert.Equal(0, await f.ProactiveCountAsync());
        Assert.Equal(0, await f.ScalarAsync("SELECT count(*) FROM narrative_intent_execution WHERE started_at IS NOT NULL"));
    }

    [Fact]
    public async Task A_source_narrative_invalidated_by_a_new_memory_epoch_is_cancelled_before_any_due_call()
    {
        await using var f = await Fixture.CreateAsync();
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "invalid-memory-epoch"));
        using var saved = await f.Http.PostAsJsonAsync("api/v1/memories",
            new CreateMemoryRequest(f.CharacterId, "preference", "用户喜欢绿茶", "", .8), Token);
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        await f.PrimeIdleAsync();
        await f.Service.RunOnceAsync(Token);
        var invalidated = Assert.Single(await f.ListAsync());
        Assert.Equal(intent.Id, invalidated.Id);
        Assert.Equal("cancelled", invalidated.State);
        Assert.Equal(0, f.DueCalls);
        Assert.Equal(0, await f.ProactiveCountAsync());
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("source_deleted")]
    public async Task Cancelling_or_deleting_source_during_provider_wait_prevents_a_late_due_message(string change)
    {
        await using var f = await Fixture.CreateAsync();
        f.BlockDue = true;
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "cancel-inflight"));
        await f.PrimeIdleAsync();
        var run = f.Service.RunOnceAsync(Token);
        await f.DueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var changed = await f.Http.DeleteAsync(change == "cancel" ? f.IntentsUrl + "/" + intent.Id
            : $"api/v1/conversations/{f.Room}/messages/{f.SourceId}", Token);
        Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync(Token));
        f.ReleaseDue.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await f.DueHandlerFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(0, await f.ProactiveCountAsync());
        Assert.Equal(0, await f.ScalarAsync("SELECT count(*) FROM narrative_outbox WHERE state=0"));
        if (change == "cancel") Assert.Equal("cancelled", Assert.Single(await f.ListAsync()).State);
        else Assert.DoesNotContain(await f.ListAsync(), x => x.Id == intent.Id && x.State is "pending" or "evaluating" or "prepared");
    }

    [Fact]
    public async Task Foreground_http_input_preempts_delayed_due_generation_and_can_still_get_its_own_reply()
    {
        await using var f = await Fixture.CreateAsync();
        f.BlockDue = true;
        await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "foreground-wins"));
        await f.PrimeIdleAsync();
        var run = f.Service.RunOnceAsync(Token);
        await f.DueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var submitted = await f.Http.PostAsJsonAsync($"api/v1/conversations/{f.Room}/turns",
            new SubmitTurnRequest("我现在回来了，请处理这条新的纠正。", Immediate: true), Token);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        f.ReleaseDue.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await f.WaitUntilAsync(async () => (await f.Database.GetRecentMessagesAsync(f.Room, 20, Token))
            .Count(x => x.Role == ChatRole.Assistant && x.Source == MessageSources.ModelReply) == 2, "foreground reply");
        Assert.Equal(0, await f.ProactiveCountAsync());
        Assert.Equal("cancelled", Assert.Single(await f.ListAsync()).State);
    }

    [Fact]
    public async Task Restart_does_not_replay_a_fulfilled_intent()
    {
        await RunWithFixtureAsync(async f =>
        {
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "restart"));
        await f.PrimeIdleAsync();
        await f.Service.RunOnceAsync(Token);
        var sent = await f.WaitForOutcomeAsync(intent.Id, "sent");
        var delivered = sent.DeliveredMessageId;
        await f.RestartBackendAsync();
        await f.PrimeIdleAsync();
        await f.Service.RunOnceAsync(Token);
        Assert.Equal(1, f.DueCalls);
        Assert.Equal(1, await f.ProactiveCountAsync());
        Assert.Equal(delivered, Assert.Single(await f.ListAsync()).DeliveredMessageId);
        });
    }

    [Fact]
    public async Task Pending_intent_after_restart_does_not_load_a_model_in_the_background()
    {
        await RunWithFixtureAsync(async f =>
        {
        await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "restart-unloaded"));
        await f.RestartBackendAsync();
        Assert.Null(f.App.Services.GetRequiredService<BackendRuntime>().LoadedComponents);
        await f.PrimeIdleAsync();
        await f.Service.RunOnceAsync(Token);
        Assert.Equal("pending", Assert.Single(await f.ListAsync()).State);
        Assert.Equal("model_not_loaded", Assert.Single(await f.ListAsync()).Reason);
        Assert.Null(f.App.Services.GetRequiredService<BackendRuntime>().LoadedComponents);
        Assert.Equal(0, f.DueCalls);
        Assert.Equal(0, await f.ProactiveCountAsync());
        Assert.Equal(0, await f.ScalarAsync("SELECT count(*) FROM narrative_intent_execution WHERE started_at IS NOT NULL"));
        });
    }

    [Fact]
    public async Task Expired_offline_intents_finish_without_generating_catch_up_messages()
    {
        await using var f = await Fixture.CreateAsync();
        for (var i = 0; i < 3; i++) await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "expired-" + i));
        f.Clock.Advance(TimeSpan.FromHours(9));
        await f.Service.RunOnceAsync(Token);
        Assert.All(await f.ListAsync(), x => Assert.Equal("expired", x.State));
        Assert.Equal(0, f.DueCalls);
        Assert.Equal(0, await f.ProactiveCountAsync());
        Assert.Equal(0, await f.ScalarAsync("SELECT count(*) FROM narrative_intent_execution WHERE started_at IS NOT NULL"));
    }

    [Fact]
    public async Task Long_offline_gap_requires_a_fresh_idle_lease_and_never_catches_up_in_a_model_call_storm()
    {
        await using var f = await Fixture.CreateAsync();
        for (var i = 0; i < 3; i++) await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "offline-" + i));
        f.Clock.Advance(TimeSpan.FromHours(3));
        await f.Service.RunOnceAsync(Token);
        Assert.Equal(0, f.DueCalls);
        Assert.All(await f.ListAsync(), x => Assert.Equal("pending", x.State));
        await f.PrimeIdleAsync();
        await f.Service.RunOnceAsync(Token);
        await f.WaitUntilAsync(async () => (await f.ListAsync()).Count(x => x.State == "sent") == 1, "one due delivery");
        await f.Service.RunOnceAsync(Token);
        await f.Service.RunOnceAsync(Token);
        Assert.Equal(1, f.DueCalls);
        Assert.Equal(1, await f.ProactiveCountAsync());
        Assert.Equal(2, (await f.ListAsync()).Count(x => x.State == "pending"));
    }

    [Fact]
    public async Task Real_five_second_hosted_timer_evaluates_a_registered_intent_without_calling_RunOnce()
    {
        await using var f = await Fixture.CreateAsync();
        Assert.Contains(f.App.Services.GetServices<IHostedService>(), x => ReferenceEquals(x, f.Service));
        var intent = await f.RegisterAsync(f.ScheduleRequest(f.SourceId, "hosted-tick"));
        await f.PrimeIdleAsync();
        // StepClock does not override CreateTimer: production PeriodicTimer waits five real seconds.
        await f.DueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await f.WaitForOutcomeAsync(intent.Id, "sent");
        Assert.Equal(1, f.DueCalls);
        Assert.Equal(1, await f.ProactiveCountAsync());
    }

    internal sealed class StepClock : TimeProvider
    {
        private readonly DateTimeOffset _origin = DateTimeOffset.UtcNow;
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => _origin.AddTicks(GetTimestamp());
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    private static async Task RunWithFixtureAsync(Func<Fixture, Task> test)
    {
        var fixture = await Fixture.CreateAsync();
        Exception? failure = null;
        try { await test(fixture); }
        catch (Exception error) { failure = error; }
        try { await fixture.DisposeAsync(); }
        catch (Exception cleanup)
        {
            if (failure is not null) throw new AggregateException("Test and fixture cleanup both failed.", failure, cleanup);
            throw;
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "pry-intent-production-" + Guid.NewGuid().ToString("N"));
        private readonly string _activityId = Guid.NewGuid().ToString("N");
        private long _activitySequence;
        private int _dueCalls;
        private int? _typingDelayMs;
        private int _acceptanceLimit;
        private WebApplication _provider = null!;
        public WebApplication App { get; private set; } = null!;
        public HttpClient Http { get; private set; } = null!;
        public StepClock Clock { get; } = new();
        public string Room { get; private set; } = null!;
        public long SourceId { get; private set; }
        public string CharacterId => App.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
        public MemoryDatabase Database => App.Services.GetRequiredService<MemoryDatabase>();
        public NarrativeIntentService Service => App.Services.GetRequiredService<NarrativeIntentService>();
        public string IntentsUrl => $"api/v1/conversations/{Room}/narrative-intents";
        public string DueMode { get; set; } = "immediate";
        public bool BlockDue { get; set; }
        public ChatUsageReport? ReportedUsage { get; set; }
        public int EmbeddingCalls;
        public int DueCalls => Volatile.Read(ref _dueCalls);
        public ConcurrentQueue<string> DueEvents { get; } = new();
        public TaskCompletionSource DueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DueHandlerFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<Fixture> CreateAsync(bool allowApi = true, int? typingDelayMs = null, int acceptanceLimit = 0)
        {
            var f = new Fixture { _typingDelayMs = typingDelayMs, _acceptanceLimit = acceptanceLimit };
            try
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
                f._provider = builder.Build();
                f._provider.MapPost("/v1/chat/completions", f.RespondAsync);
                f._provider.MapPost("/v1/embeddings", async (HttpContext context) =>
                {
                    Interlocked.Increment(ref f.EmbeddingCalls);
                    await context.Response.WriteAsJsonAsync(new { data = new[] { new { embedding = new[] { 1f, 0f } } },
                        usage = new { prompt_tokens = 3, total_tokens = 3 } }, context.RequestAborted);
                });
                await f._provider.StartAsync(Token);
                await f.StartBackendAsync();
                using var created = await f.Http.PostAsJsonAsync("api/v1/conversations", new CreateConversationRequest(f.CharacterId), Token);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                f.Room = (await created.Content.ReadFromJsonAsync<ConversationRoom>(Token))!.Id;
                using var input = await f.Http.PostAsJsonAsync($"api/v1/conversations/{f.Room}/turns",
                    new SubmitTurnRequest("请稍后在允许联系时继续聊今天收拾画具这件事。", Immediate: true), Token);
                Assert.Equal(HttpStatusCode.Accepted, input.StatusCode);
                f.SourceId = (await input.Content.ReadFromJsonAsync<SubmitTurnResponse>(Token))!.MessageId;
                await f.WaitUntilAsync(async () => (await f.Database.GetRecentMessagesAsync(f.Room, 20, Token)).Any(x => x.Role == ChatRole.Assistant), "seed reply");
                await f.SavePolicyAsync();
                if (allowApi) await f.SaveApiPolicyAsync(true);
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }

        private async Task RespondAsync(HttpContext context)
        {
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var currentEvent = payload.RootElement.GetProperty("messages").EnumerateArray()
                .Last(x => x.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
            var seqs = Regex.Matches(currentEvent, @"\[seq=(\d+)\]").Select(x => long.Parse(x.Groups[1].Value)).Distinct().ToArray();
            var due = seqs.Length == 0;
            if (due) { Interlocked.Increment(ref _dueCalls); DueEvents.Enqueue(currentEvent); DueStarted.TrySetResult(); }
            try
            {
                if (due && BlockDue) await ReleaseDue.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
                var mode = due ? DueMode : "immediate";
                var prose = mode == "silence" ? "她还在整理画具，暂时没有开口。" : due ? "她收好画具，说：「现在空下来啦。」" : "她点头说：「收到。」";
                var output = JsonSerializer.Serialize(new { prose, mode, perceivedSeqs = seqs });
                var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync($"data: {chunk}\n\n", context.RequestAborted);
                if (ReportedUsage is { } usage)
                {
                    var report = JsonSerializer.Serialize(new { choices = Array.Empty<object>(), usage = new {
                        prompt_tokens = usage.PromptTokens, completion_tokens = usage.CompletionTokens, total_tokens = usage.TotalTokens } });
                    await context.Response.WriteAsync($"data: {report}\n\n", context.RequestAborted);
                }
                await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            finally { if (due) DueHandlerFinished.TrySetResult(); }
        }

        private async Task StartBackendAsync()
        {
            App = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = _directory;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(_directory, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Configuration["Pry:ReplyEngine"] = "narrator"; host.Configuration["Pry:ExperimentalNarrator"] = "true";
                host.Configuration["Pry:NarrativeProposalVersion"] = "1";
                host.Configuration["Pry:AcceptanceApiCallLimit"] = _acceptanceLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
                host.Services.AddSingleton<TimeProvider>(Clock); host.Logging.ClearProviders();
            }, token: Token);
            await App.StartAsync(Token);
            Assert.Same(Clock, App.Services.GetRequiredService<TimeProvider>());
            Http = App.CreateBackendHttpClient();
            var runtime = App.Services.GetRequiredService<BackendRuntime>();
            var endpoint = _provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ActiveModelId = "intent-test", ActiveVisionModelId = null, ActiveEmbeddingModelId = null,
                CustomModels = [new ModelProfile { Id = "intent-test", DisplayName = "intent-test", ModelName = "intent-test",
                    Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512 }],
                TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10,
                    EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1,
                    TypingStyle = _typingDelayMs is { } delay ? new() { MinDelayMs = delay, MaxDelayMs = delay } : new() }
            }, Token);
        }

        public async Task SavePolicyAsync(bool enabled = true, bool quiet = false)
        {
            var path = $"api/v1/characters/{CharacterId}/proactive-policy";
            var current = (await Http.GetFromJsonAsync<ProactivePolicyResponse>(path, Token))!;
            var minute = Clock.GetUtcNow().Hour * 60 + Clock.GetUtcNow().Minute;
            using var saved = await Http.PutAsJsonAsync(path, new SaveProactivePolicyRequest(current.Revision, Room, enabled,
                IdleSeconds: 60, MinimumIntervalSeconds: 60, DailyLimit: 3, TimeZoneId: "UTC",
                QuietStartMinute: (minute + 1435) % 1440, QuietEndMinute: (minute + 5) % 1440, QuietHoursEnabled: quiet), Token);
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(Token));
        }

        public async Task<ApiCallPolicyResponse> SaveApiPolicyAsync(bool enabled, int dailyLimit = 3, string modelId = "intent-test")
        {
            var current = (await Http.GetFromJsonAsync<ApiUsageResponse>($"api/v1/models/{modelId}/api-usage", Token))!.Policy;
            using var saved = await Http.PutAsJsonAsync($"api/v1/models/{modelId}/api-call-policy",
                new SaveApiCallPolicyRequest(current.Revision, enabled, dailyLimit), Token);
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(Token));
            return (await saved.Content.ReadFromJsonAsync<ApiCallPolicyResponse>(Token))!;
        }

        public async Task ConfigureEmbeddingAsync()
        {
            var runtime = App.Services.GetRequiredService<BackendRuntime>();
            var endpoint = _provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ActiveEmbeddingModelId = "embedding-test", CustomModels = runtime.Preferences.CustomModels.Append(new ModelProfile {
                    Id = "embedding-test", DisplayName = "synthetic embedding", ModelName = "embedding-test", Provider = "openai-compatible", BaseUrl = endpoint + "/v1",
                    Capabilities = new(false, Embeddings: true), ContextSize = 2048, MaxOutputTokens = 1 }).ToArray()
            }, Token);
        }

        public async Task AddSecondTextModelAsync()
        {
            var runtime = App.Services.GetRequiredService<BackendRuntime>();
            var current = runtime.Preferences.CustomModels.Single(x => x.Id == "intent-test");
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                CustomModels = runtime.Preferences.CustomModels.Append(current with {
                    Id = "intent-other", DisplayName = "other synthetic API", ModelName = "provider-other" }).ToArray()
            }, Token);
        }

        public ScheduleNarrativeIntentRequest ScheduleRequest(long source, string key) => new(source, key,
            Clock.GetUtcNow().AddSeconds(60), Clock.GetUtcNow().AddHours(8));

        public async Task<NarrativeIntentResponse> RegisterAsync(ScheduleNarrativeIntentRequest request)
        {
            using var response = await Http.PostAsJsonAsync(IntentsUrl, request, Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
            return (await response.Content.ReadFromJsonAsync<NarrativeIntentResponse>(Token))!;
        }

        public async Task PrimeIdleAsync()
        {
            // Real API heartbeats every 15 observed seconds keep the 45-second lease alive.
            await ReportAsync();
            for (var i = 0; i < 4; i++) { Clock.Advance(TimeSpan.FromSeconds(15)); await ReportAsync(); }
            var snapshot = App.Services.GetRequiredService<CompanionActivityService>().Snapshot(Room);
            Assert.True(snapshot.Fresh); Assert.False(snapshot.Busy); Assert.True(snapshot.TargetMatches);
            Assert.True(snapshot.IdleFor >= TimeSpan.FromSeconds(60));
        }

        private async Task ReportAsync()
        {
            using var response = await Http.PutAsJsonAsync("api/v1/companion/activity/" + _activityId,
                new ReportCompanionActivityRequest(++_activitySequence, Room, 86400), Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
        }

        public async Task RestartBackendAsync()
        {
            try
            {
                Http.Dispose(); await App.StopAsync(Token); await App.DisposeAsync();
                await StartBackendAsync();
            }
            catch (Exception error)
            {
                TestContext.Current.TestOutputHelper?.WriteLine("Restart failed before fixture cleanup: " + error);
                throw;
            }
        }

        public async Task<NarrativeIntentResponse[]> ListAsync() =>
            (await Http.GetFromJsonAsync<NarrativeIntentResponse[]>(IntentsUrl, Token))!;

        public async Task<NarrativeIntentResponse> WaitForOutcomeAsync(string id, string outcome)
        {
            await WaitUntilAsync(async () => (await ListAsync()).Any(x => x.Id == id && x.State == outcome), outcome);
            return (await ListAsync()).Single(x => x.Id == id);
        }

        public async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            do { if (await condition()) return; await Task.Delay(25, Token); } while (DateTime.UtcNow < deadline);
            Assert.Fail("Timed out waiting for " + description);
        }

        public async Task<int> ProactiveCountAsync() =>
            (await Database.GetRecentMessagesAsync(Room, 100, Token)).Count(x => x.Source == MessageSources.Proactive);

        public async Task<long> ScalarAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "memory.db")};Pooling=False");
            await connection.OpenAsync(Token); await using var command = connection.CreateCommand(); command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync(Token));
        }

        public async ValueTask DisposeAsync()
        {
            ReleaseDue.TrySetResult();
            Http?.Dispose();
            if (App is not null) { await App.StopAsync(); await App.DisposeAsync(); }
            if (_provider is not null) { await _provider.StopAsync(); await _provider.DisposeAsync(); }
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(_directory, "memory.db"), _directory);
        }
    }
}
