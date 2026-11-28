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
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Inference;
using Xunit;

namespace Pry.Api.Tests;

public sealed class NarrativeProductionTests
{
    [Theory]
    [InlineData("immediate", 1, "Completed")]
    [InlineData("silence", 0, "DoNothing")]
    [InlineData("malformed", 0, "Failed")]
    [InlineData("provider-failure", 0, "Failed")]
    public async Task Actual_session_delivers_or_silences_or_reports_error_without_legacy_fallback(
        string mode, int expectedMessages, string expectedOutcome)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "pry-narrator-" + Guid.NewGuid().ToString("N"));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var provider = builder.Build();
        var calls = 0;
        string? prompt = null;
        provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            calls++;
            if (mode == "provider-failure")
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            prompt = string.Join("\n", payload.RootElement.GetProperty("messages").EnumerateArray()
                .Select(x => x.GetProperty("content").GetString()));
            var seq = long.Parse(Regex.Match(prompt, @"\[seq=(\d+)\]").Groups[1].Value);
            var output = mode == "malformed" ? "{broken" : JsonSerializer.Serialize(new
            {
                prose = mode == "silence" ? "她继续整理书架，暂时没有开口。" : "她抬头说：「收到。」",
                mode, perceivedSeqs = new[] { seq }
            });
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await provider.StartAsync(token);
        try
        {
            var endpoint = provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = directory;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Configuration["Pry:ReplyEngine"] = "narrator";
                host.Configuration["Pry:ExperimentalNarrator"] = "true";
                host.Configuration["Pry:NarrativeProposalVersion"] = "1";
                host.Logging.ClearProviders();
            }, token: token);
            await app.StartAsync(token);
            var runtime = app.Services.GetRequiredService<BackendRuntime>();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ActiveModelId = "test", ActiveVisionModelId = null,
                CustomModels = [new ModelProfile { Id = "test", DisplayName = "test", ModelName = "test",
                    Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512 }],
                TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10,
                    EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1 }
            }, token);
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var sessions = app.Services.GetRequiredService<ConversationSessionService>();
            await db.EnsureConversationAsync("room", runtime.Characters[0].Id, token);
            var receipt = await sessions.SubmitAsync("room", new SubmitTurnRequest("production-input", Immediate: true), token);
            ConversationRuntimeStateResponse state;
            var deadline = DateTime.UtcNow.AddSeconds(20);
            do
            {
                await Task.Delay(30, token);
                state = await sessions.GetRuntimeStateAsync("room", token);
            } while (!state.RecentTurns.Any(x => x.Outcome == expectedOutcome) && DateTime.UtcNow < deadline);
            Assert.Contains(state.RecentTurns, x => x.Outcome == expectedOutcome);
            Assert.Equal("narrator", state.ReplyEngine);
            Assert.Equal(1, calls);
            if (mode == "provider-failure")
                Assert.Contains(state.RecentTurns, x => x.OutcomeReason == ProviderErrorCodes.ModelUnavailable);
            else
            {
                Assert.Contains("production-input", prompt!);
                Assert.Contains($"[seq={receipt.MessageId}]", prompt!);
            }
            var messages = await db.GetRecentMessagesAsync("room", 20, token);
            Assert.Equal(expectedMessages, messages.Count(x => x.Role == ChatRole.Assistant));
            if (expectedMessages == 1) Assert.Equal("收到。", messages.Single(x => x.Role == ChatRole.Assistant).Content);
            if (mode == "immediate")
            {
                await sessions.SubmitAsync("room", new SubmitTurnRequest("second-production-input", Immediate: true), token);
                deadline = DateTime.UtcNow.AddSeconds(20);
                do
                {
                    await Task.Delay(30, token);
                    messages = await db.GetRecentMessagesAsync("room", 20, token);
                } while (messages.Count(x => x.Role == ChatRole.Assistant) != 2 && DateTime.UtcNow < deadline);
                Assert.Equal(2, messages.Count(x => x.Role == ChatRole.Assistant));
                Assert.Equal(2, calls);
                Assert.Contains("她抬头说", prompt!);
                Assert.Contains("second-production-input", prompt!);
            }
            await app.StopAsync(token);
            await app.DisposeAsync();
            var reopened = new MemoryDatabase(Path.Combine(directory, "memory.db"));
            await reopened.InitializeAsync(token);
            Assert.Equal(messages.Count, (await reopened.GetRecentMessagesAsync("room", 20, token)).Count);
        }
        finally
        {
            await provider.StopAsync(token);
            SqliteTestPools.Clear(Path.Combine(directory, "memory.db"));
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
