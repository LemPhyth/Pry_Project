using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class NarrativeBoundaryProductionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_or_delete_during_provider_wait_cannot_commit_or_deliver_and_releases_generation(bool delete)
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await Fixture.CreateAsync(delayFirst: true, token: token);
        await host.Database.EnsureConversationAsync("interrupted", host.CharacterId, token);
        await host.Sessions.SubmitAsync("interrupted", new SubmitTurnRequest("late-response-must-not-exist", Immediate: true), token);
        await host.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(15), token);

        if (delete) await host.Sessions.DeleteConversationAsync("interrupted", false, token).WaitAsync(TimeSpan.FromSeconds(10), token);
        else await host.Sessions.CancelAsync("interrupted", token).WaitAsync(TimeSpan.FromSeconds(10), token);
        host.ReleaseFirst.TrySetResult();
        await host.FirstHandlerFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

        Assert.Equal(0, await host.ScalarAsync("SELECT count(*) FROM narrative_entries WHERE conversation_id='interrupted'", token));
        Assert.Equal(0, await host.ScalarAsync("SELECT count(*) FROM narrative_outbox WHERE conversation_id='interrupted'", token));
        Assert.DoesNotContain(await host.Database.GetRecentMessagesAsync("interrupted", 20, token), x => x.Role == ChatRole.Assistant);
        if (delete) Assert.Null(await host.Database.GetConversationAsync("interrupted", token));
        else Assert.Contains((await host.Sessions.GetRuntimeStateAsync("interrupted", token)).RecentTurns, x => x.Outcome == "Interrupted");

        // A subsequent real Session round exercises release of the singleton generation gate.
        var followUpRoom = delete ? "after-delete" : "interrupted";
        if (delete) await host.Database.EnsureConversationAsync(followUpRoom, host.CharacterId, token);
        await host.Sessions.SubmitAsync(followUpRoom, new SubmitTurnRequest("fresh-input-after-interruption", Immediate: true), token);
        await host.WaitForAssistantAsync(followUpRoom, 1, token);
        Assert.Equal(2, host.Requests.Count);
        Assert.Equal(1, await host.ScalarAsync("SELECT count(*) FROM narrative_entries", token));
        Assert.Equal(1, await host.ScalarAsync("SELECT count(*) FROM narrative_outbox WHERE state=1 AND delivered_message_id IS NOT NULL", token));
        if (delete) Assert.Null(await host.Database.GetConversationAsync("interrupted", token));
    }

    [Fact]
    public async Task Shared_character_accepts_older_message_ids_after_another_room_committed()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await Fixture.CreateAsync(debounceMs: 30_000, token: token);
        await host.Database.EnsureConversationAsync("older-room", host.CharacterId, token);
        await host.Database.EnsureConversationAsync("newer-room", host.CharacterId, token);
        var older = await host.Sessions.SubmitAsync("older-room", new SubmitTurnRequest("older-id-buffered"), token);
        var newer = await host.Sessions.SubmitAsync("newer-room", new SubmitTurnRequest("newer-id-first", Immediate: true), token);
        Assert.True(older.MessageId < newer.MessageId);
        await host.WaitForAssistantAsync("newer-room", 1, token);
        Assert.Single(host.Requests);
        Assert.Contains("newer-id-first", host.Requests.Single().CurrentEvent);
        Assert.Equal(0, await host.ScalarAsync("SELECT count(*) FROM narrative_entries WHERE conversation_id='older-room'", token));

        var trigger = await host.Sessions.SubmitAsync("older-room", new SubmitTurnRequest("flush-older-input", Immediate: true), token);
        await host.WaitForAssistantAsync("older-room", 1, token);
        Assert.Equal(2, host.Requests.Count);
        var olderRequest = host.Requests.Last();
        Assert.Contains("older-id-buffered", olderRequest.CurrentEvent);
        Assert.Contains("flush-older-input", olderRequest.CurrentEvent);
        Assert.Equal(new long[] { 2, 3 }, olderRequest.Seqs);
        Assert.Equal(1, await host.ScalarAsync("SELECT count(*) FROM character_instance", token));
        Assert.Equal(2, await host.ScalarAsync("SELECT count(*) FROM narrative_entries", token));
        Assert.Equal(3, await host.ScalarAsync("SELECT processed_through_seq FROM character_instance", token));
        Assert.Equal(2, await host.ScalarAsync("SELECT story_version FROM character_instance", token));
        // Provenance stays real database IDs even though narrative sequence numbers belong to the instance.
        using var candidate = JsonDocument.Parse(await host.TextAsync("SELECT payload FROM memory_candidates WHERE conversation_id='older-room'", token));
        Assert.Equal(new[] { older.MessageId, trigger.MessageId }, candidate.RootElement.GetProperty("InputMessageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray());
    }

    [Fact]
    public async Task Null_character_legacy_room_binds_actual_fallback_before_recording_input_scope()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await Fixture.CreateAsync(token: token);
        await host.Database.EnsureConversationAsync("unbound-room", null, token);
        Assert.Null((await host.Database.GetConversationAsync("unbound-room", token))!.CharacterId);
        var receipt = await host.Sessions.SubmitAsync("unbound-room", new SubmitTurnRequest("bind-this-real-input", Immediate: true), token);
        await host.WaitForAssistantAsync("unbound-room", 1, token);
        Assert.Equal(host.CharacterId, (await host.Database.GetConversationAsync("unbound-room", token))!.CharacterId);
        Assert.Equal(host.CharacterId, await host.TextAsync("SELECT character_id FROM character_instance", token));
        Assert.Equal("character:" + host.CharacterId, await host.TextAsync("SELECT scope_key FROM memory_scope_conversations WHERE conversation_id='unbound-room'", token));
        using var candidate = JsonDocument.Parse(await host.TextAsync("SELECT payload FROM memory_candidates WHERE conversation_id='unbound-room'", token));
        Assert.Equal(host.CharacterId, candidate.RootElement.GetProperty("Scope").GetProperty("CharacterId").GetString());
        Assert.Equal(new[] { receipt.MessageId }, candidate.RootElement.GetProperty("InputMessageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray());
    }

    [Fact]
    public async Task First_experimental_start_rejects_an_existing_unmarked_legacy_chat_directory()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "pry-narrator-existing-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "memory.db");
        try
        {
            var database = new MemoryDatabase(path);
            await database.InitializeAsync(token);
            await database.EnsureConversationAsync("existing-legacy-room", "existing-character", token);
            var messageId = await database.AddMessageAsync("existing-legacy-room", ChatRole.User, "keep-existing-data", null, token);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await using var app = await BackendApplication.BuildAsync(configure: host => Configure(host, directory), token: token);
            });
            Assert.Contains("fresh", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(directory, "reply-engine.txt")));
            Assert.Equal("existing-character", (await database.GetConversationAsync("existing-legacy-room", token))!.CharacterId);
            Assert.Equal(messageId, Assert.Single(await database.GetRecentMessagesAsync("existing-legacy-room", 20, token)).Id);
        }
        finally { SqliteTestPools.ClearAndDeleteRoot(path, directory); }
    }

    private static void Configure(WebApplicationBuilder host, string directory)
    {
        host.Configuration["Pry:DataDirectory"] = directory;
        host.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
        host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
        host.Configuration["Pry:ReplyEngine"] = "narrator";
        host.Configuration["Pry:ExperimentalNarrator"] = "true";
        host.Logging.ClearProviders();
    }

    private sealed record RecordedRequest(string CurrentEvent, long[] Seqs);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory;
        private readonly WebApplication _provider;
        private readonly WebApplication _app;
        public readonly TaskCompletionSource FirstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource FirstHandlerFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<RecordedRequest> Requests = new();
        public MemoryDatabase Database => _app.Services.GetRequiredService<MemoryDatabase>();
        public ConversationSessionService Sessions => _app.Services.GetRequiredService<ConversationSessionService>();
        public string CharacterId => _app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;

        private Fixture(string directory, WebApplication provider, WebApplication app)
        { _directory = directory; _provider = provider; _app = app; }

        public static async Task<Fixture> CreateAsync(bool delayFirst = false, int debounceMs = 1, CancellationToken token = default)
        {
            var directory = Path.Combine(Path.GetTempPath(), "pry-narrator-boundary-" + Guid.NewGuid().ToString("N"));
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var provider = builder.Build();
            Fixture? fixture = null;
            provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
            {
                using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                var currentEvent = payload.RootElement.GetProperty("messages").EnumerateArray()
                    .Last(x => x.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
                var seqs = Regex.Matches(currentEvent, @"\[seq=(\d+)\]").Select(x => long.Parse(x.Groups[1].Value)).Distinct().ToArray();
                fixture!.Requests.Enqueue(new RecordedRequest(currentEvent, seqs));
                var first = fixture.Requests.Count == 1;
                if (first) fixture.FirstRequest.TrySetResult();
                try
                {
                    // Deliberately let the provider finish late even when its caller has cancelled.
                    if (first && delayFirst) await fixture.ReleaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                    var output = JsonSerializer.Serialize(new { prose = "她抬头说：「收到。」", mode = "immediate", perceivedSeqs = seqs });
                    var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
                    context.Response.ContentType = "text/event-stream";
                    await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
                finally { if (first) fixture.FirstHandlerFinished.TrySetResult(); }
            });
            await provider.StartAsync(token);
            WebApplication? app = null;
            try
            {
                var endpoint = provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                app = await BackendApplication.BuildAsync(configure: host => Configure(host, directory), token: token);
                fixture = new Fixture(directory, provider, app);
                await app.StartAsync(token);
                var runtime = app.Services.GetRequiredService<BackendRuntime>();
                await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
                {
                    ActiveModelId = "boundary-test", ActiveVisionModelId = null,
                    CustomModels = [new ModelProfile { Id = "boundary-test", DisplayName = "boundary-test", ModelName = "boundary-test",
                        Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512 }],
                    TurnTakingOverride = new TurnTakingSettings { DebounceMs = debounceMs, MaxPendingMs = 60_000,
                        EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1 }
                }, token);
                return fixture;
            }
            catch
            {
                if (app is not null) await app.DisposeAsync();
                await provider.DisposeAsync();
                SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
                throw;
            }
        }

        public async Task WaitForAssistantAsync(string room, int count, CancellationToken token)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            do
            {
                if ((await Database.GetRecentMessagesAsync(room, 20, token)).Count(x => x.Role == ChatRole.Assistant) == count) return;
                await Task.Delay(25, token);
            } while (DateTime.UtcNow < deadline);
            var state = await Sessions.GetRuntimeStateAsync(room, token);
            Assert.Fail($"Assistant delivery did not reach {count}; phase={state.Phase}, outcomes={string.Join(',', state.RecentTurns.Select(x => x.Outcome))}.");
        }

        public async Task<long> ScalarAsync(string sql, CancellationToken token)
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "memory.db")};Pooling=False");
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand(); command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync(token));
        }

        public async Task<string> TextAsync(string sql, CancellationToken token)
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "memory.db")};Pooling=False");
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand(); command.CommandText = sql;
            return (string)(await command.ExecuteScalarAsync(token))!;
        }

        public async ValueTask DisposeAsync()
        {
            ReleaseFirst.TrySetResult();
            await _app.StopAsync();
            await _app.DisposeAsync();
            await _provider.StopAsync();
            await _provider.DisposeAsync();
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(_directory, "memory.db"), _directory);
        }
    }
}
