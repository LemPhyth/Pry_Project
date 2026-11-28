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
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class AutomaticMemoryProductionTests
{
    [Fact]
    public async Task Ordinary_http_chat_learns_via_real_worker_and_retrieves_after_host_restart_without_losing_manual_memory()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "pry-auto-memory-" + Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(directory, "memory.db");
        var prompts = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var provider = builder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var request = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var messages = request.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            prompts.Enqueue(string.Join("\n", messages
                .Where(x => x.GetProperty("role").GetString() == "system")
                .Select(x => x.GetProperty("content").GetString())));
            var current = messages.Last(x => x.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
            var seqs = Regex.Matches(current, @"\[seq=(\d+)\]").Select(m => long.Parse(m.Groups[1].Value)).Distinct().ToArray();
            var reply = JsonSerializer.Serialize(new
            {
                version = 2, prose = "她轻轻点头：「记住了，你喜欢咖啡。」", mode = "immediate",
                perceivedSeqs = seqs, cognitions = Array.Empty<object>(), changes = Array.Empty<object>(), intentions = Array.Empty<object>()
            });
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = reply }, finish_reason = "stop" } } });
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await provider.StartAsync(token);
        try
        {
            var endpoint = provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            string characterId;
            long manualId;
            long learnedId;
            long inputId;
            await using (var app = await StartBackend(directory, endpoint, token))
            {
                using var http = app.CreateBackendHttpClient();
                var runtime = app.Services.GetRequiredService<BackendRuntime>();
                characterId = runtime.Characters[0].Id;
                var db = app.Services.GetRequiredService<MemoryDatabase>();
                Assert.Contains(app.Services.GetServices<IHostedService>(), x => x is MemoryConsolidationService);
                using var manualResponse = await http.PostAsJsonAsync("api/v1/memories",
                    new CreateMemoryRequest(characterId, "preference", "用户喜欢红茶", "", .8), token);
                Assert.Equal(HttpStatusCode.Created, manualResponse.StatusCode);
                manualId = (await manualResponse.Content.ReadFromJsonAsync<MemoryRecord>(token))!.Id;
                // A real legacy room has no character binding; production session creation must fill it in.
                await db.EnsureConversationAsync("legacy-room", null, token);
                using var submitted = await http.PostAsJsonAsync("api/v1/conversations/legacy-room/turns",
                    new SubmitTurnRequest("我喜欢咖啡。", Immediate: true), token);
                Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
                inputId = (await submitted.Content.ReadFromJsonAsync<SubmitTurnResponse>(token))!.MessageId;
                Assert.True(inputId > 0);
                await WaitForCompletedTurn(app, "legacy-room", token);
                var history = await db.GetRecentMessagesAsync("legacy-room", 20, token);
                var assistant = Assert.Single(history, x => x.Role == ChatRole.Assistant);
                Assert.Equal("记住了，你喜欢咖啡。", assistant.Content);
                Assert.Equal(MessageSources.ModelReply, assistant.Source);
                Assert.Equal(inputId, Assert.Single(history, x => x.Role == ChatRole.User).Id);
                Assert.Equal(characterId, (await db.GetConversationAsync("legacy-room", token))!.CharacterId);

                // Do not call Enqueue/Claim/Complete/ProcessOne: the actual five-second hosted worker must run.
                var scope = MemoryScope.ForCharacter(characterId);
                var rows = await db.LongTerm.ListAsync(scope, token);
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (!rows.Any(x => x.Record.Summary == "用户喜欢咖啡") && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(75, token);
                    rows = await db.LongTerm.ListAsync(scope, token);
                }
                var learned = Assert.Single(rows, x => x.Record.Summary == "用户喜欢咖啡");
                learnedId = learned.Record.Id;
                Assert.Equal("extraction", learned.Origin);
                Assert.Equal("active", learned.Status);
                Assert.Equal(inputId, learned.Record.SourceMessageId);
                Assert.Equal(new MemoryEvidence(inputId, "legacy-room", "我喜欢咖啡。"), Assert.Single(learned.Evidence));
                var manual = Assert.Single(rows, x => x.Record.Id == manualId);
                Assert.Equal("manual", manual.Origin);
                Assert.Equal("用户喜欢红茶", manual.Record.Summary);
                Assert.Empty(manual.Evidence);
                var found = await http.GetFromJsonAsync<MemoryRecord[]>(
                    $"api/v1/memories?characterId={Uri.EscapeDataString(characterId)}&query={Uri.EscapeDataString("咖啡")}", token);
                Assert.Contains(found!, x => x.Id == learnedId);
                Assert.Equal("succeeded", await Scalar(databasePath,
                    "SELECT state FROM memory_candidates WHERE conversation_id='legacy-room'", token));
                Assert.Single(prompts);
                await app.StopAsync(token);
            }

            // A different host and a fresh room prove durable retrieval, without using old chat history as a shortcut.
            await using (var restarted = await StartBackend(directory, endpoint, token))
            {
                using var http = restarted.CreateBackendHttpClient();
                var db = restarted.Services.GetRequiredService<MemoryDatabase>();
                var rows = await db.LongTerm.ListAsync(MemoryScope.ForCharacter(characterId), token);
                Assert.Equal(inputId, Assert.Single(rows, x => x.Record.Id == learnedId).Record.SourceMessageId);
                var manual = Assert.Single(rows, x => x.Record.Id == manualId);
                Assert.Equal("manual", manual.Origin);
                Assert.Equal("用户喜欢红茶", manual.Record.Summary);
                await db.EnsureConversationAsync("fresh-room", characterId, token);
                Assert.Empty(await db.GetRecentMessagesAsync("fresh-room", 20, token));
                using var submitted = await http.PostAsJsonAsync("api/v1/conversations/fresh-room/turns",
                    new SubmitTurnRequest("聊聊咖啡和红茶。", Immediate: true), token);
                Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
                await WaitForCompletedTurn(restarted, "fresh-room", token);
                Assert.Equal(2, prompts.Count);
                var retrievalPrompt = prompts.Last();
                Assert.Contains("用户喜欢咖啡", retrievalPrompt);
                Assert.Contains("用户喜欢红茶", retrievalPrompt);
                await restarted.StopAsync(token);
            }
        }
        finally
        {
            await provider.StopAsync(token);
            SqliteTestPools.ClearAndDeleteRoot(databasePath, directory);
        }
    }

    private static async Task<WebApplication> StartBackend(string directory, string endpoint, CancellationToken token)
    {
        var app = await BackendApplication.BuildAsync(configure: host =>
        {
            host.Configuration["Pry:DataDirectory"] = directory;
            host.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
            host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
            host.Logging.ClearProviders();
        }, token: token);
        await app.StartAsync(token);
        var runtime = app.Services.GetRequiredService<BackendRuntime>();
        await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
        {
            ActiveModelId = "test", ActiveVisionModelId = null, ActiveEmbeddingModelId = null,
            CustomModels = [new ModelProfile { Id = "test", DisplayName = "test", ModelName = "test",
                Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512 }],
            TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10,
                EnableListeningSignals = false, ReplyFrequency = 1, MinReplyMessages = 1, MaxReplyMessages = 1 }
        }, token);
        return app;
    }

    private static async Task WaitForCompletedTurn(WebApplication app, string room, CancellationToken token)
    {
        var sessions = app.Services.GetRequiredService<ConversationSessionService>();
        var state = await sessions.GetRuntimeStateAsync(room, token);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!state.RecentTurns.Any(x => x.Outcome is "Completed" or "Failed" or "DoNothing") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, token);
            state = await sessions.GetRuntimeStateAsync(room, token);
        }
        Assert.Equal("narrator", state.ReplyEngine);
        Assert.Contains(state.RecentTurns, x => x.Outcome == "Completed");
    }

    private static async Task<object?> Scalar(string database, string sql, CancellationToken token)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(token);
    }
}
