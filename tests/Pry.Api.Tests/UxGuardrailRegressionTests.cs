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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Backup;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class UxGuardrailRegressionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Stop_mid_generation_cancels_as_Interrupted_without_turn_failed_and_next_turn_succeeds()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pry-ux-stop-" + Guid.NewGuid().ToString("N"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        providerBuilder.Logging.ClearProviders();
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            var call = Interlocked.Increment(ref calls);
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var current = payload.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
            var seqs = Regex.Matches(current, @"\[seq=(\d+)\]").Select(m => long.Parse(m.Groups[1].Value)).Distinct().ToArray();
            if (call == 1)
            {
                started.TrySetResult();
                try { await release.Task.WaitAsync(TimeSpan.FromSeconds(30), context.RequestAborted); }
                catch (OperationCanceledException) { return; }
            }
            var body = JsonSerializer.Serialize(new
            {
                version = 2, prose = "她轻轻点头：「好的，继续吧。」", mode = "immediate",
                perceivedSeqs = seqs, cognitions = Array.Empty<object>(), changes = Array.Empty<object>(), intentions = Array.Empty<object>()
            });
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = body }, finish_reason = "stop" } } });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await provider.StartAsync(Token);
        try
        {
            var endpoint = provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = directory;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Logging.ClearProviders();
            }, token: Token);
            await app.StartAsync(Token);
            using var http = app.CreateBackendHttpClient();
            var runtime = app.Services.GetRequiredService<BackendRuntime>();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ActiveModelId = "ux-test", ActiveVisionModelId = null,
                CustomModels = [new ModelProfile { Id = "ux-test", DisplayName = "ux-test", ModelName = "ux-test",
                    Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512 }],
                TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10, EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1 }
            }, Token);
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = runtime.Characters[0].Id;
            await db.EnsureConversationAsync("room-stop", characterId, Token);

            using var first = await http.PostAsJsonAsync("api/v1/conversations/room-stop/turns", new SubmitTurnRequest("先说一半", Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

            using var cancel = await http.PostAsync("api/v1/conversations/room-stop/turns/cancel", null, Token);
            Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
            release.TrySetResult();

            var deadline = DateTime.UtcNow.AddSeconds(10);
            ConversationRuntimeStateResponse? state = null;
            while (DateTime.UtcNow < deadline)
            {
                state = await http.GetFromJsonAsync<ConversationRuntimeStateResponse>("api/v1/conversations/room-stop/runtime-state", Token);
                if (state!.RecentTurns.Any(t => t.Outcome == "Interrupted")) break;
                await Task.Delay(25, Token);
            }
            Assert.NotNull(state);
            Assert.Contains(state!.RecentTurns, t => t.Outcome == "Interrupted");
            Assert.DoesNotContain(state.RecentTurns, t => t.Outcome == "Failed");

            // Next normal turn succeeds cleanly without getting stuck.
            using var second = await http.PostAsJsonAsync("api/v1/conversations/room-stop/turns", new SubmitTurnRequest("再来一句", Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
            var deadline2 = DateTime.UtcNow.AddSeconds(10);
            IReadOnlyList<ChatMessage> messages = [];
            while (DateTime.UtcNow < deadline2)
            {
                messages = await db.GetRecentMessagesAsync("room-stop", 20, Token);
                if (messages.Any(m => m.Role == ChatRole.Assistant)) break;
                await Task.Delay(25, Token);
            }
            Assert.Equal("好的，继续吧。", Assert.Single(messages, m => m.Role == ChatRole.Assistant).Content);
            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
        }
    }

    [Fact]
    public async Task Typing_a_next_draft_during_foreground_generation_does_not_cancel_or_discard_the_active_reply()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pry-ux-typing-" + Guid.NewGuid().ToString("N"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        providerBuilder.Logging.ClearProviders();
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            Interlocked.Increment(ref calls);
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var current = payload.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
            var seqs = Regex.Matches(current, @"\[seq=(\d+)\]").Select(m => long.Parse(m.Groups[1].Value)).Distinct().ToArray();
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), context.RequestAborted);
            var body = JsonSerializer.Serialize(new
            {
                version = 2, prose = "她微微一笑：「我听见啦。」", mode = "immediate",
                perceivedSeqs = seqs, cognitions = Array.Empty<object>(), changes = Array.Empty<object>(), intentions = Array.Empty<object>()
            });
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = body }, finish_reason = "stop" } } });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await provider.StartAsync(Token);
        try
        {
            var endpoint = provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = directory;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Logging.ClearProviders();
            }, token: Token);
            await app.StartAsync(Token);
            using var http = app.CreateBackendHttpClient();
            var runtime = app.Services.GetRequiredService<BackendRuntime>();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ActiveModelId = "ux-typing", ActiveVisionModelId = null,
                CustomModels = [new ModelProfile { Id = "ux-typing", DisplayName = "ux-typing", ModelName = "ux-typing",
                    Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512 }],
                TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10, EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1 }
            }, Token);
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            await db.EnsureConversationAsync("room-typing", runtime.Characters[0].Id, Token);

            using var first = await http.PostAsJsonAsync("api/v1/conversations/room-typing/turns", new SubmitTurnRequest("第一句话", Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

            // User starts typing their next draft while the active reply is still generating.
            using var typing = await http.PutAsJsonAsync($"api/v1/companion/activity/{Guid.NewGuid():N}",
                new ReportCompanionActivityRequest(1, "room-typing", 0, IsTyping: true), Token);
            Assert.Equal(HttpStatusCode.OK, typing.StatusCode);
            release.TrySetResult();

            var deadline = DateTime.UtcNow.AddSeconds(10);
            IReadOnlyList<ChatMessage> messages = [];
            while (DateTime.UtcNow < deadline)
            {
                messages = await db.GetRecentMessagesAsync("room-typing", 20, Token);
                if (messages.Any(m => m.Role == ChatRole.Assistant)) break;
                await Task.Delay(25, Token);
            }
            Assert.Equal("我听见啦。", Assert.Single(messages, m => m.Role == ChatRole.Assistant).Content);
            Assert.Equal(1, Volatile.Read(ref calls));
            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
        }
    }

    [Fact]
    public async Task Adding_a_manual_memory_does_not_blind_Narrator_to_prior_chat_history()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pry-ux-memhist-" + Guid.NewGuid().ToString("N"));
        var prompts = new ConcurrentQueue<string>();
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        providerBuilder.Logging.ClearProviders();
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var all = string.Join("\n", payload.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()));
            prompts.Enqueue(all);
            var current = payload.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
            var seqs = Regex.Matches(current, @"\[seq=(\d+)\]").Select(m => long.Parse(m.Groups[1].Value)).Distinct().ToArray();
            var body = JsonSerializer.Serialize(new
            {
                version = 2, prose = "她笑了笑：「嗯，我记得。」", mode = "immediate",
                perceivedSeqs = seqs, cognitions = Array.Empty<object>(), changes = Array.Empty<object>(), intentions = Array.Empty<object>()
            });
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = body }, finish_reason = "stop" } } });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await provider.StartAsync(Token);
        try
        {
            var endpoint = provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = directory;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Logging.ClearProviders();
            }, token: Token);
            await app.StartAsync(Token);
            using var http = app.CreateBackendHttpClient();
            var runtime = app.Services.GetRequiredService<BackendRuntime>();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ActiveModelId = "ux-mem", ActiveVisionModelId = null,
                CustomModels = [new ModelProfile { Id = "ux-mem", DisplayName = "ux-mem", ModelName = "ux-mem",
                    Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512 }],
                TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10, EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1 }
            }, Token);
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = runtime.Characters[0].Id;
            await db.EnsureConversationAsync("room-mem", characterId, Token);

            using (var r1 = await http.PostAsJsonAsync("api/v1/conversations/room-mem/turns", new SubmitTurnRequest("刚才我们聊到蓝色风筝", Immediate: true), Token))
                Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);
            var d1 = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < d1 && (await db.GetRecentMessagesAsync("room-mem", 20, Token)).Count(m => m.Role == ChatRole.Assistant) < 1)
                await Task.Delay(25, Token);

            // Adding a manual memory must NOT blind Narrator to prior chat messages.
            using (var mem = await http.PostAsJsonAsync("api/v1/memories",
                new CreateMemoryRequest(characterId, "preference", "用户喜欢桂花茶", "", .8), Token))
                Assert.Equal(HttpStatusCode.Created, mem.StatusCode);

            using (var r2 = await http.PostAsJsonAsync("api/v1/conversations/room-mem/turns", new SubmitTurnRequest("我们刚才在聊什么？", Immediate: true), Token))
                Assert.Equal(HttpStatusCode.Accepted, r2.StatusCode);
            var d2 = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < d2 && (await db.GetRecentMessagesAsync("room-mem", 20, Token)).Count(m => m.Role == ChatRole.Assistant) < 2)
                await Task.Delay(25, Token);

            Assert.Equal(2, prompts.Count);
            Assert.Contains("蓝色风筝", prompts.Last());
            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
        }
    }

    [Fact]
    public async Task Local_DPAPI_credential_store_encrypts_keys_without_exposing_them_in_preferences_or_backups()
    {
        Assert.True(BackupInclusionPolicy.IsDeniedFile("credentials.dpapi"));
        if (!OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(Path.GetTempPath(), "pry-ux-dpapi-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = directory;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Logging.ClearProviders();
            }, token: Token);
            await app.StartAsync(Token);
            using var http = app.CreateBackendHttpClient();
            var secret = string.Concat("synthetic-", "dpapi-credential-", "987654");

            using var created = await http.PostAsJsonAsync("api/v1/models/network", new SaveNetworkModelRequest(
                "My Remote API", "test-model", "https://example.invalid/v1", new ModelCapabilities { Text = true },
                32768, 1024, 0.7, 0, "remote", false, ["network"], ApiKey: secret), Token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var profile = (await created.Content.ReadFromJsonAsync<ModelProfileResponse>(Token))!;
            Assert.True(profile.HasApiKey);

            var rawPrefs = await File.ReadAllTextAsync(Path.Combine(directory, "preferences.json"), Token);
            Assert.DoesNotContain(secret, rawPrefs, StringComparison.Ordinal);

            var dpapiPath = Path.Combine(directory, "credentials.dpapi");
            Assert.True(File.Exists(dpapiPath));
            Assert.DoesNotContain(secret, await File.ReadAllTextAsync(dpapiPath, Token), StringComparison.Ordinal);

            var reloadedStore = new LocalCredentialStore(directory);
            Assert.Equal(secret, reloadedStore.GetApiKey(profile.Id));

            using var cleared = await http.PutAsJsonAsync($"api/v1/models/network/{profile.Id}", new SaveNetworkModelRequest(
                "My Remote API", "test-model", "", new ModelCapabilities { Text = true },
                32768, 1024, 0.7, 0, "remote", false, ["network"], ApiKey: null, ClearApiKey: true), Token);
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
            var afterClear = (await cleared.Content.ReadFromJsonAsync<ModelProfileResponse>(Token))!;
            Assert.False(afterClear.HasApiKey);
            Assert.Null(new LocalCredentialStore(directory).GetApiKey(profile.Id));
            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
        }
    }
}
