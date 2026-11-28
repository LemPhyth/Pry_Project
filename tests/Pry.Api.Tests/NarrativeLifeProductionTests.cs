using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pry.Api.Narrative;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

// Real input HTTP -> controlled Provider -> atomic proposal -> production scheduler -> real SQLite.
// Only the wake clock is controlled; no intent, source, scene or delivery is hand-inserted.
public sealed class NarrativeLifeProductionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Life_off_and_API_off_each_prevent_a_due_model_request()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ApiPolicy(true); f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Service.RunOnceAsync(Token); Assert.Equal(0, f.DueCalls);
        await f.Life(true); await f.ApiPolicy(false);
        await f.Service.RunOnceAsync(Token); Assert.Equal(0, f.DueCalls);
        Assert.Equal("api_background_disabled", Assert.Single(await f.Intents()).Reason);
        Assert.Equal(0, (await f.Usage()).BackgroundCalls);
    }

    [Fact]
    public async Task Native_metadata_is_visible_and_cancellable_with_all_permissions_off_without_authorizing_a_model_call()
    {
        await using var f=await Fixture.CreateAsync();
        Assert.False((await f.Continuity()).LifePolicy.Enabled);
        Assert.False((await f.Usage()).Policy.AllowBackgroundCalls);
        var contact=(await f.Http.GetFromJsonAsync<ProactivePolicyResponse>($"api/v1/characters/{f.CharacterId}/proactive-policy",Token))!;
        Assert.False(contact.Enabled);
        var baselineAssistants=(await f.Messages()).Count(x=>x.Role==ChatRole.Assistant);
        await f.Service.RunOnceAsync(Token); // A real timer wake may synchronize metadata without evaluating it.
        var native=Assert.Single(await f.Intents());
        Assert.Equal("pending",native.State);Assert.Equal("life_disabled",native.Reason);
        Assert.Equal("narrative_commit",native.SourceKind);Assert.Null(native.SourceMessageId);
        Assert.False(string.IsNullOrWhiteSpace(native.SourceCommitId));
        Assert.Equal(0,f.DueCalls);Assert.Equal(0,(await f.Usage()).BackgroundCalls);
        using(var cancelled=await f.Http.DeleteAsync($"api/v1/conversations/{f.Room}/narrative-intents/{native.Id}",Token))
            Assert.Equal(HttpStatusCode.NoContent,cancelled.StatusCode);
        Assert.Equal("cancelled",Assert.Single(await f.Intents()).State);
        await f.Life(true);await f.ApiPolicy(true);f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Service.RunOnceAsync(Token);
        var final=Assert.Single(await f.Intents());
        Assert.Equal(native.Id,final.Id);Assert.Equal("cancelled",final.State);
        Assert.Equal(0,f.DueCalls);Assert.Equal(0,(await f.Usage()).BackgroundCalls);
        Assert.Equal(baselineAssistants,(await f.Messages()).Count(x=>x.Role==ChatRole.Assistant));
        Assert.Equal(0,await f.ProactiveMessages());
    }

    [Fact]
    public async Task Native_intent_world_update_uses_real_source_without_contact_and_stays_completed_after_restart()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Life(true); await f.ApiPolicy(true); f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Service.RunOnceAsync(Token);
        var completed = Assert.Single(await f.Intents());
        Assert.Equal("narrative_commit", completed.SourceKind); Assert.Null(completed.SourceMessageId);
        Assert.False(string.IsNullOrEmpty(completed.SourceCommitId)); Assert.Equal("advanced", completed.State);
        Assert.Equal("她在合成工作室整理画具。", (await f.Continuity()).Scene);
        Assert.Equal(1, f.DueCalls); Assert.Equal(0, await f.ProactiveMessages());
        Assert.Equal(1, (await f.Messages()).Count(x => x.Role == ChatRole.Assistant));
        var call = Assert.Single((await f.Usage()).RecentCalls, x => x.Purpose == ApiCallPurposes.BackgroundIntent);
        Assert.Equal("world_updated", call.Outcome); Assert.Equal("provider", call.UsageStatus);
        Assert.Equal(18, call.TotalTokens); Assert.False(call.Delivered);
        await f.Restart(); await f.Service.RunOnceAsync(Token);
        Assert.Equal("advanced", Assert.Single(await f.Intents()).State); Assert.Equal(1, f.DueCalls);
        Assert.Equal("她在合成工作室整理画具。", (await f.Continuity()).Scene);
    }

    [Fact]
    public async Task Existing_motive_can_be_enabled_then_scene_advances_once_per_wake_without_catchup_or_messages()
    {
        await using var f = await Fixture.CreateAsync(nativeIntent: false);
        Assert.NotNull((await f.Continuity()).Motive);
        await f.Life(true, 60); await f.ApiPolicy(true); f.Clock.Advance(TimeSpan.FromSeconds(65));
        await f.Service.RunOnceAsync(Token);
        var scene = Assert.Single(await f.Intents());
        Assert.Equal("scene", scene.SourceKind); Assert.Equal("advanced", scene.State); Assert.Null(scene.SourceMessageId);
        Assert.Equal(1, f.DueCalls); Assert.Equal(0, await f.ProactiveMessages());
        await f.Service.RunOnceAsync(Token); Assert.Equal(1, f.DueCalls);
        f.Clock.Advance(TimeSpan.FromHours(12)); await f.Service.RunOnceAsync(Token);
        Assert.Equal(2, f.DueCalls); Assert.Equal(0, await f.ProactiveMessages());
        Assert.Equal(2, (await f.Usage()).RecentCalls.Count(x => x.Purpose == ApiCallPurposes.BackgroundScene));
    }

    [Fact]
    public async Task World_only_immediate_output_is_rejected_without_silently_stripping_the_message_or_advancing_state()
    {
        await using var f = await Fixture.CreateAsync();
        f.DueMode = "immediate"; await f.Life(true); await f.ApiPolicy(true);
        f.Clock.Advance(TimeSpan.FromMinutes(2)); await f.Service.RunOnceAsync(Token);
        Assert.Equal(1, f.DueCalls); Assert.Equal("failed", Assert.Single(await f.Intents()).State);
        Assert.Null((await f.Continuity()).Scene); Assert.Equal(0, await f.ProactiveMessages());
        Assert.Equal("rejected", Assert.Single((await f.Usage()).RecentCalls, x => x.Purpose == ApiCallPurposes.BackgroundIntent).Outcome);
    }

    [Fact]
    public async Task A_same_source_scene_does_not_run_immediately_after_the_native_intent_has_already_advanced_it()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Life(true, 60); await f.ApiPolicy(true); f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Service.RunOnceAsync(Token); Assert.Equal(1, f.DueCalls);
        await f.Service.RunOnceAsync(Token); Assert.Equal(1, f.DueCalls);
        Assert.Contains(await f.Intents(), x => x.SourceKind == "scene" && x.State == "cancelled");
        Assert.Contains(await f.Intents(), x => x.SourceKind == "narrative_commit" && x.State == "advanced");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Source_deletion_or_life_off_on_while_provider_is_blocked_cannot_commit_a_late_world_update(bool lifeOffOn)
    {
        await using var f = await Fixture.CreateAsync();
        f.BlockDue = true; await f.Life(true); await f.ApiPolicy(true); f.Clock.Advance(TimeSpan.FromMinutes(2));
        var pending = f.Service.RunOnceAsync(Token);
        await f.DueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        if (lifeOffOn) { await f.Life(false); await f.Life(true); }
        else
        {
            using var deleted = await f.Http.DeleteAsync($"api/v1/conversations/{f.Room}/messages/{f.SourceId}", Token);
            Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync(Token));
        }
        f.ReleaseDue.TrySetResult(); await pending.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(0, await f.ProactiveMessages()); Assert.Null((await f.Continuity()).Scene);
        Assert.DoesNotContain(await f.Intents(), x => x.State is "advanced" or "sent");
        var usage = await f.Usage(); Assert.Equal(1, usage.BackgroundCalls);
        Assert.DoesNotContain(usage.RecentCalls.Where(x => x.Purpose == ApiCallPurposes.BackgroundIntent), x => x.Outcome == "world_updated");
    }

    [Fact]
    public async Task Input_in_another_room_does_not_cancel_an_unrelated_world_evaluation()
    {
        await using var f = await Fixture.CreateAsync();
        using var created = await f.Http.PostAsJsonAsync("api/v1/conversations", new CreateConversationRequest(f.CharacterId), Token);
        var other = (await created.Content.ReadFromJsonAsync<ConversationRoom>(Token))!;
        f.BlockDue = true; await f.Life(true); await f.ApiPolicy(true); f.Clock.Advance(TimeSpan.FromMinutes(2));
        var pending = f.Service.RunOnceAsync(Token); await f.DueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var input = await f.Http.PostAsJsonAsync($"api/v1/conversations/{other.Id}/turns", new SubmitTurnRequest("另一房间的合成输入", Immediate: true), Token);
        Assert.Equal(HttpStatusCode.Accepted, input.StatusCode);
        f.ReleaseDue.TrySetResult(); await pending.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal("advanced", Assert.Single(await f.Intents()).State); Assert.Equal(0, await f.ProactiveMessages());
    }

    [Fact]
    public async Task Contact_enabled_native_intent_still_uses_the_unique_real_delivery_path()
    {
        await using var f = await Fixture.CreateAsync();
        f.DueMode = "immediate"; await f.Life(true); await f.ApiPolicy(true); await f.Contact(); await f.PrimeIdle();
        await f.Service.RunOnceAsync(Token);
        Assert.Equal("sent", Assert.Single(await f.Intents()).State); Assert.Equal(1, await f.ProactiveMessages());
        Assert.Equal(1, f.DueCalls);
        var usage=await f.Usage();
        Assert.Equal(2,usage.DeliveredMessages);
        Assert.True(Assert.Single(usage.RecentCalls,x=>x.Purpose==ApiCallPurposes.BackgroundIntent).Delivered);
    }

    [Fact]
    public async Task Explicit_user_followup_with_life_off_can_deliver_once_without_authorizing_native_or_scene_life()
    {
        await using var f=await Fixture.CreateAsync(nativeIntent:false);
        Assert.False((await f.Continuity()).LifePolicy.Enabled);
        f.DueMode="immediate"; await f.ApiPolicy(true); await f.Contact();
        var requested=await f.RegisterUserFollowup(); await f.PrimeIdle();
        await f.Service.RunOnceAsync(Token);
        var sent=Assert.Single(await f.Intents());
        Assert.Equal(requested.Id,sent.Id); Assert.Equal("user_message",sent.SourceKind);
        Assert.Equal(f.SourceId,sent.SourceMessageId); Assert.Equal("sent",sent.State);
        Assert.Equal(1,f.DueCalls); Assert.Equal(1,await f.ProactiveMessages());
        Assert.False((await f.Continuity()).LifePolicy.Enabled);
        f.Clock.Advance(TimeSpan.FromDays(2)); await f.Service.RunOnceAsync(Token);
        Assert.Equal(1,f.DueCalls); Assert.Equal(1,await f.ProactiveMessages());
        Assert.All(await f.Intents(),x=>Assert.Equal("user_message",x.SourceKind));
    }

    [Fact]
    public async Task Explicit_user_followup_with_life_and_contact_off_does_not_turn_into_world_only_work()
    {
        await using var f=await Fixture.CreateAsync(nativeIntent:false);
        Assert.False((await f.Continuity()).LifePolicy.Enabled);
        await f.ApiPolicy(true); await f.RegisterUserFollowup(); f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Service.RunOnceAsync(Token);
        var waiting=Assert.Single(await f.Intents());
        Assert.Equal("user_message",waiting.SourceKind); Assert.Equal("pending",waiting.State);
        Assert.Equal("disabled",waiting.Reason);
        Assert.Equal(0,f.DueCalls); Assert.Equal(0,await f.ProactiveMessages());
        Assert.Null((await f.Continuity()).Scene); Assert.Equal(0,(await f.Usage()).BackgroundCalls);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-life-production-" + Guid.NewGuid().ToString("N"));
        private readonly string _activityId = Guid.NewGuid().ToString("N");
        private long _activitySequence;
        private int _dueCalls;
        private bool _nativeIntent;
        private WebApplication _provider = null!;
        private WebApplication _app = null!;
        public HttpClient Http { get; private set; } = null!;
        public ControlledClock Clock { get; } = new();
        public string Room { get; private set; } = null!;
        public long SourceId { get; private set; }
        public string CharacterId => _app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
        public MemoryDatabase Database => _app.Services.GetRequiredService<MemoryDatabase>();
        public NarrativeIntentService Service => _app.Services.GetRequiredService<NarrativeIntentService>();
        public int DueCalls => Volatile.Read(ref _dueCalls);
        public string DueMode { get; set; } = "silence";
        public bool BlockDue { get; set; }
        public TaskCompletionSource DueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Events { get; } = new();

        public static async Task<Fixture> CreateAsync(bool nativeIntent = true)
        {
            var f = new Fixture { _nativeIntent = nativeIntent };
            try
            {
                var builder = WebApplication.CreateSlimBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
                f._provider = builder.Build(); f._provider.MapPost("/v1/chat/completions", f.Respond);
                await f._provider.StartAsync(Token); await f.Start();
                using var created = await f.Http.PostAsJsonAsync("api/v1/conversations", new CreateConversationRequest(f.CharacterId), Token);
                f.Room = (await created.Content.ReadFromJsonAsync<ConversationRoom>(Token))!.Id;
                using var input = await f.Http.PostAsJsonAsync($"api/v1/conversations/{f.Room}/turns", new SubmitTurnRequest("请安排你自己的合成画具整理计划。", Immediate: true), Token);
                Assert.Equal(HttpStatusCode.Accepted, input.StatusCode);
                f.SourceId = (await input.Content.ReadFromJsonAsync<SubmitTurnResponse>(Token))!.MessageId;
                var sessions=f._app.Services.GetRequiredService<ConversationSessionService>();
                // Message insertion precedes CloseTurn; the one-shot due wake requires this same idle gate.
                await f.Wait(async () => (await f.Messages()).Any(x => x.Role == ChatRole.Assistant)
                    && !sessions.HasActiveTurnsIn(f.Room));
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }

        private async Task Respond(HttpContext context)
        {
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var text = payload.RootElement.GetProperty("messages").EnumerateArray().Last(x => x.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
            var seqs = Regex.Matches(text, @"\[seq=(\d+)\]").Select(x => long.Parse(x.Groups[1].Value)).Distinct().ToArray();
            var due = seqs.Length == 0;
            if (due) { Interlocked.Increment(ref _dueCalls); Events.Enqueue(text); DueStarted.TrySetResult(); }
            if (due && BlockDue) await ReleaseDue.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
            var prose = !due ? "她打算整理画具，说：「收到。」" : DueMode == "immediate"
                ? "她整理一部分画具，说：「整理了一部分，还没完成。」" : "她在合成工作室整理画具，尚未完成，也没有联系用户。";
            var changes = due ? new[] { new { domain = "scene", text = "她在合成工作室整理画具。" } }
                : new[] { new { domain = "motive", text = "她想整理自己的合成画具，尚未完成。" } };
            var output = JsonSerializer.Serialize(new { version = 2, prose, mode = due ? DueMode : "immediate", perceivedSeqs = seqs,
                cognitions = Array.Empty<object>(), changes,
                intentions = !due && _nativeIntent ? new[] { new { topic = "重新评估自己的画具整理计划", afterSeconds = 60, ttlSeconds = 3600 } } : [] });
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
            try
            {
                await context.Response.WriteAsync($"data: {chunk}\n\n", context.RequestAborted);
                await context.Response.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":7,\"total_tokens\":18}}\n\ndata: [DONE]\n\n", context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        }

        private async Task Start()
        {
            _app = await BackendApplication.BuildAsync(configure: builder =>
            {
                builder.Configuration["Pry:DataDirectory"] = _root; builder.Configuration["Pry:ModelsDirectory"] = Path.Combine(_root, "models");
                builder.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                builder.Configuration["Pry:ReplyEngine"] = "narrator"; builder.Configuration["Pry:ExperimentalNarrator"] = "true";
                builder.Configuration["Pry:NarrativeProposalVersion"] = "2"; builder.Services.AddSingleton<TimeProvider>(Clock); builder.Logging.ClearProviders();
            }, token: Token);
            await _app.StartAsync(Token);
            // Exercise the production RunOnce with a controlled wake; no parallel wall-clock timer races the assertions.
            await Service.StopAsync(Token);
            Http = _app.CreateBackendHttpClient();
            var runtime = _app.Services.GetRequiredService<BackendRuntime>();
            var endpoint = _provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ActiveModelId = "life-model", ActiveVisionModelId = null, ActiveEmbeddingModelId = null,
                CustomModels = [new ModelProfile { Id = "life-model", DisplayName = "synthetic", ModelName = "synthetic", Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 1024 }],
                TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10, EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1 }
            }, Token);
        }

        public async Task Life(bool enabled, int interval = 7200)
        {
            var snapshot = await Continuity();
            using var response = await Http.PutAsJsonAsync($"api/v1/characters/{CharacterId}/narrative-life-policy",
                new SaveNarrativeLifePolicyRequest(snapshot.LifePolicy.Revision, enabled, interval, Guid.NewGuid().ToString("N")), Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
        }
        public async Task ApiPolicy(bool enabled)
        {
            var current = (await Usage()).Policy;
            using var response = await Http.PutAsJsonAsync("api/v1/models/life-model/api-call-policy", new SaveApiCallPolicyRequest(current.Revision, enabled, 10), Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
        }
        public async Task Contact()
        {
            var path = $"api/v1/characters/{CharacterId}/proactive-policy";
            var current = (await Http.GetFromJsonAsync<ProactivePolicyResponse>(path, Token))!;
            using var response = await Http.PutAsJsonAsync(path, new SaveProactivePolicyRequest(current.Revision, Room, true,
                IdleSeconds: 60, MinimumIntervalSeconds: 60, DailyLimit: 3, TimeZoneId: "UTC", QuietHoursEnabled: false), Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
        }
        public async Task PrimeIdle()
        {
            for (var i = 0; i < 5; i++)
            {
                if (i > 0) Clock.Advance(TimeSpan.FromSeconds(15));
                using var response = await Http.PutAsJsonAsync("api/v1/companion/activity/" + _activityId,
                    new ReportCompanionActivityRequest(++_activitySequence, Room, 86400), Token);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
            }
        }
        public async Task<NarrativeIntentResponse> RegisterUserFollowup()
        {
            using var response=await Http.PostAsJsonAsync($"api/v1/conversations/{Room}/narrative-intents",
                new ScheduleNarrativeIntentRequest(SourceId,Guid.NewGuid().ToString("N"),Clock.GetUtcNow().AddSeconds(60),Clock.GetUtcNow().AddHours(1)),Token);
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync(Token));
            return (await response.Content.ReadFromJsonAsync<NarrativeIntentResponse>(Token))!;
        }
        public Task<NarrativeContinuityResponse> Continuity() => Get<NarrativeContinuityResponse>($"api/v1/characters/{CharacterId}/narrative-continuity");
        public Task<NarrativeIntentResponse[]> Intents() => Get<NarrativeIntentResponse[]>($"api/v1/conversations/{Room}/narrative-intents");
        public Task<ApiUsageResponse> Usage() => Get<ApiUsageResponse>("api/v1/models/life-model/api-usage");
        private async Task<T> Get<T>(string url) => (await Http.GetFromJsonAsync<T>(url, Token))!;
        public Task<IReadOnlyList<ChatMessage>> Messages() => Database.GetRecentMessagesAsync(Room, 100, Token);
        public async Task<int> ProactiveMessages() => (await Messages()).Count(x => x.Source == MessageSources.Proactive);
        public async Task Restart() { Http.Dispose(); await _app.StopAsync(Token); await _app.DisposeAsync(); await Start(); }
        private async Task Wait(Func<Task<bool>> check)
        {
            var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 15;
            while (Stopwatch.GetTimestamp() < until) { if (await check()) return; await Task.Delay(25, Token); }
            Assert.Fail("Timed out waiting for real synthetic seed delivery.");
        }
        public async ValueTask DisposeAsync()
        {
            ReleaseDue.TrySetResult(); Http?.Dispose();
            if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
            if (_provider is not null) { await _provider.StopAsync(); await _provider.DisposeAsync(); }
            if (Directory.Exists(_root)) SqliteTestPools.ClearAndDeleteRoot(Path.Combine(_root, "memory.db"), _root);
        }
    }

    private sealed class ControlledClock : TimeProvider
    {
        private long _offset;
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _offset));
        public override long GetTimestamp() => base.GetTimestamp() + (long)(TimeSpan.FromTicks(Interlocked.Read(ref _offset)).TotalSeconds * TimestampFrequency);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _offset, by.Ticks);
    }
}
