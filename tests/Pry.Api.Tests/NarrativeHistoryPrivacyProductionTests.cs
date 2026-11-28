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
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

// Production HTTP -> actual OpenAI-compatible adapter -> controlled loopback Provider.
// No paid API, GUI, hand-inserted narrative/memory/dependency/delivery rows or real user data.
public sealed class NarrativeHistoryPrivacyProductionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Sensitive = "咖啡";
    private const string DerivedMarker = "HISTORY_COPY_7";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalidated_cross_room_delivered_history_is_not_reintroduced_into_the_next_actual_provider_prompt(bool forgetMemory)
    {
        await using var f = await Fixture.Create();
        var first = await f.Round(f.SourceRoom, "我喜欢咖啡。");
        var memory = await f.WaitForFact();
        Assert.Equal(first.User, memory.Record.SourceMessageId);
        var derived = await f.Round(f.DerivedRoom, "我喜欢什么？");
        Assert.Contains(Sensitive, f.Requests.ToArray()[1].System);
        Assert.Contains(Sensitive, derived.Assistant.Content);
        Assert.Contains(DerivedMarker, derived.Assistant.Content);
        using var erased = forgetMemory
            ? await f.Http.DeleteAsync($"api/v1/memories/{memory.Record.Id}?characterId={Uri.EscapeDataString(f.CharacterId)}", Token)
            : await f.Http.DeleteAsync($"api/v1/conversations/{f.SourceRoom}/messages/{first.User}", Token);
        Assert.True(erased.IsSuccessStatusCode, await erased.Content.ReadAsStringAsync(Token));
        var facts = await f.Database.LongTerm.ListAsync(MemoryScope.ForCharacter(f.CharacterId), Token);
        Assert.DoesNotContain(facts, x => x.Status == "active" && x.Record.Summary.Contains(Sensitive, StringComparison.Ordinal));
        var recorded = Assert.Single(await f.Messages(f.DerivedRoom), x => x.Id == derived.Assistant.Id);
        Assert.Equal(derived.Assistant.Content, recorded.Content); // deletion/forgetting is not a fictional retraction of delivery
        Assert.Empty(await f.Database.EligibleNarrativeHistoryAsync([recorded], Token));
        var forgetBefore = await f.Database.NarrativeForgetBoundaryAsync(f.CharacterId, Token);
        if (forgetMemory) Assert.True(forgetBefore >= derived.Assistant.Id);
        else Assert.Equal(0, forgetBefore); // proves the record-deletion case exercises the invalid-source filter, not the broad forget watermark
        await f.Round(f.DerivedRoom, "接着说一句吧。");
        Assert.Equal(3, f.Requests.Count);
        var actual = f.Requests.Last();
        // New user input contains neither marker: these could only return through stale context.
        Assert.DoesNotContain(Sensitive, actual.Current);
        Assert.DoesNotContain(Sensitive, actual.System);
        Assert.DoesNotContain(DerivedMarker, actual.System);
        Assert.Contains("接着说一句吧。", actual.Current);
    }

    [Fact]
    public async Task Withdrawing_expression_feedback_preserves_the_real_delivered_record_while_excluding_its_invalidated_descendant_context()
    {
        await using var f = await Fixture.Create();
        var first = await f.Round(f.SourceRoom, "我喜欢咖啡。");
        await f.WaitForFact(); await f.Feedback(f.SourceRoom, first.Assistant.Id, true);
        var continuity = (await f.Http.GetFromJsonAsync<NarrativeContinuityResponse>($"api/v1/characters/{f.CharacterId}/narrative-continuity", Token))!;
        Assert.Contains(continuity.Experiences, x => x.MessageId == first.Assistant.Id && x.Status == "active");
        // A pure own-fact lookup deliberately excludes expression habits. Exercise a normal
        // narrative request that actually receives the approved expression before withdrawing it.
        var derived = await f.Round(f.DerivedRoom, "用刚才认可的语气，聊聊我喜欢什么和咖啡。");
        Assert.Contains("柔性表达参考", f.Requests.Last().System);
        Assert.Contains(first.Assistant.Content, f.Requests.Last().System);
        Assert.Contains(DerivedMarker, derived.Assistant.Content);
        await f.Feedback(f.SourceRoom, first.Assistant.Id, false);
        var history = await f.Messages(f.DerivedRoom);
        Assert.Equal(derived.Assistant.Content, Assert.Single(history, x => x.Id == derived.Assistant.Id).Content);
        Assert.Empty(await f.Database.EligibleNarrativeHistoryAsync([derived.Assistant], Token));
        await f.Round(f.DerivedRoom, "接着说一句吧。");
        // The fact remains valid and may independently be recalled. The stale assistant copy must not.
        Assert.DoesNotContain(DerivedMarker, f.Requests.Last().System);
        Assert.Contains(await f.Messages(f.DerivedRoom), x => x.Id == derived.Assistant.Id && x.Content.Contains(DerivedMarker, StringComparison.Ordinal));
    }

    private sealed record Captured(string System, string Current);
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "qa-hist-" + Guid.NewGuid().ToString("N"));
        private WebApplication _provider = null!, _app = null!;
        public HttpClient Http { get; private set; } = null!;
        public ConcurrentQueue<Captured> Requests { get; } = new();
        public string SourceRoom { get; private set; } = null!;
        public string DerivedRoom { get; private set; } = null!;
        public string CharacterId => _app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
        public MemoryDatabase Database => _app.Services.GetRequiredService<MemoryDatabase>();
        public static async Task<Fixture> Create()
        {
            var f = new Fixture();
            try
            {
                var provider = WebApplication.CreateSlimBuilder(); provider.WebHost.UseUrls("http://127.0.0.1:0"); provider.Logging.ClearProviders();
                f._provider = provider.Build(); f._provider.MapPost("/v1/chat/completions", f.Respond); await f._provider.StartAsync(Token);
                f._app = await BackendApplication.BuildAsync(configure: builder => {
                    builder.Configuration["Pry:DataDirectory"] = f._root; builder.Configuration["Pry:ModelsDirectory"] = Path.Combine(f._root, "models");
                    builder.Configuration["Pry:Url"] = "http://127.0.0.1:0"; builder.Configuration["Pry:ReplyEngine"] = "narrator";
                    builder.Configuration["Pry:ExperimentalNarrator"] = "true"; builder.Configuration["Pry:NarrativeProposalVersion"] = "2";
                    builder.Logging.ClearProviders(); }, token: Token);
                await f._app.StartAsync(Token); f.Http = f._app.CreateBackendHttpClient();
                var runtime = f._app.Services.GetRequiredService<BackendRuntime>();
                var endpoint = f._provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with {
                    ActiveModelId = "privacy-model", ActiveVisionModelId = null, ActiveEmbeddingModelId = null, ExplicitExpressionFeedback = true,
                    CustomModels = [new ModelProfile { Id = "privacy-model", DisplayName = "synthetic", ModelName = "synthetic", Provider = "openai-compatible",
                        BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 1024 }],
                    TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10, EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1 }
                }, Token);
                f.SourceRoom = await f.NewRoom(); f.DerivedRoom = await f.NewRoom(); return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }
        private async Task Respond(HttpContext context)
        {
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var messages = payload.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            var system = string.Join("\n", messages.Where(x => x.GetProperty("role").GetString() == "system").Select(x => x.GetProperty("content").GetString()));
            var current = messages.Last(x => x.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
            Requests.Enqueue(new(system, current));
            var quote = current.Contains("我喜欢什么", StringComparison.Ordinal) ? "你提过喜欢咖啡，HISTORY_COPY_7。"
                : current.Contains("我喜欢咖啡", StringComparison.Ordinal) ? "好呀。" : "接着聊吧。";
            var seqs = Regex.Matches(current, @"\[seq=(\d+)\]").Select(x => long.Parse(x.Groups[1].Value)).Distinct().ToArray();
            var output = JsonSerializer.Serialize(new { version = 2, prose = "她点头，说：「" + quote + "」", mode = "immediate", perceivedSeqs = seqs,
                cognitions = Array.Empty<object>(), changes = Array.Empty<object>(), intentions = Array.Empty<object>() });
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
            await context.Response.WriteAsync($"data: {chunk}\n\n", context.RequestAborted);
            await context.Response.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":7,\"total_tokens\":18}}\n\ndata: [DONE]\n\n", context.RequestAborted);
        }
        private async Task<string> NewRoom()
        {
            using var response = await Http.PostAsJsonAsync("api/v1/conversations", new CreateConversationRequest(CharacterId), Token);
            Assert.True(response.IsSuccessStatusCode); return (await response.Content.ReadFromJsonAsync<ConversationRoom>(Token))!.Id;
        }
        public async Task<(long User, ChatMessage Assistant)> Round(string room, string text)
        {
            using var response = await Http.PostAsJsonAsync($"api/v1/conversations/{room}/turns", new SubmitTurnRequest(text, Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode); var id = (await response.Content.ReadFromJsonAsync<SubmitTurnResponse>(Token))!.MessageId;
            ChatMessage? assistant = null;
            await Wait(async () => { assistant = (await Messages(room)).FirstOrDefault(x => x.Id > id && x.Role == ChatRole.Assistant); return assistant is not null; });
            return (id, assistant!);
        }
        public async Task<MemoryEntry> WaitForFact()
        {
            MemoryEntry? memory = null;
            await Wait(async () => { memory = (await Database.LongTerm.ListAsync(MemoryScope.ForCharacter(CharacterId), Token))
                .FirstOrDefault(x => x.Status == "active" && x.Record.Summary == "用户喜欢咖啡"); return memory is not null; });
            return memory!;
        }
        public async Task Feedback(string room, long message, bool approved)
        {
            var route = $"api/v1/conversations/{room}/messages/{message}/expression-feedback";
            var current = (await Http.GetFromJsonAsync<NarrativeFeedbackStateResponse>(route, Token))!; Assert.True(current.Eligible);
            using var response = await Http.PostAsJsonAsync(route, new ExpressionFeedbackRequest(approved, Guid.NewGuid().ToString("N"), current.Revision), Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
        }
        public Task<IReadOnlyList<ChatMessage>> Messages(string room) => Database.GetRecentMessagesAsync(room, 40, Token);
        private static async Task Wait(Func<Task<bool>> condition)
        {
            var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20;
            while (Stopwatch.GetTimestamp() < until) { if (await condition()) return; await Task.Delay(25, Token); }
            Assert.Fail("Timed out waiting for synthetic production delivery/consolidation.");
        }
        public async ValueTask DisposeAsync()
        {
            Http?.Dispose(); if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
            if (_provider is not null) { await _provider.StopAsync(); await _provider.DisposeAsync(); }
            if (Directory.Exists(_root)) SqliteTestPools.ClearAndDeleteRoot(Path.Combine(_root, "memory.db"), _root);
        }
    }
}
