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
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

// Real HTTP, real runtime delivery and hosted extraction, with an isolated loopback SSE provider.
// The provider supplies deliberately wrong character beliefs; it is not a real-model quality test.
public sealed class OwnFactRecallContextProductionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Belief = "她以为自己不记得用户的偏好，旧认知锚点。";
    private const string OldAnswer = "我还不记得你喜欢和不喜欢什么，旧回答锚点。";
    private const string Expression = "慢慢来，柔性表达锚点。";
    private const string Overlay = "她在安静的合成房间，定性近况锚点。";
    private const string Question = "你记得我现在喜欢和不喜欢什么吗？";

    [Theory]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public async Task Explicit_own_fact_recall_excludes_wrong_soft_context_but_preserves_history_and_normal_continuation(int version, bool learnFacts)
    {
        await using var f = await Fixture.Create(version);
        long? source = null;
        if (learnFacts)
        {
            source = (await f.Round("我现在不喜欢红茶，喜欢咖啡。")).User;
            foreach (var summary in new[] { "用户不喜欢红茶", "用户喜欢咖啡" })
            {
                var memory = await f.WaitForFact(summary);
                Assert.Equal(source, memory.Record.SourceMessageId);
                Assert.Equal(source, Assert.Single(memory.Evidence).MessageId);
                Assert.Equal("correction", memory.Origin); // explicit current-polarity compound statement
            }
        }
        var expression = await f.Round("用你习惯的语气说一句吧。", expression: true);
        if (version == 2)
        {
            await f.Feedback(expression.Assistant.Id);
            Assert.Contains((await f.Snapshot()).Experiences, x => x.MessageId == expression.Assistant.Id && x.Status == "active");
        }
        var wrong = await f.Round("说说你刚才的迟疑。", belief: true);
        if (version == 2) Assert.Contains((await f.Cognitions()).Items, x => x.Text.StartsWith(Belief, StringComparison.Ordinal) && x.Status == "active");
        var recalled = await f.Round(Question);
        var actual = f.Requests.Last();
        Assert.Contains(Question, actual.Current);
        Assert.Contains("合成Canon锚点", actual.System);
        Assert.DoesNotContain(Belief, actual.System);
        Assert.DoesNotContain(OldAnswer, actual.System);
        Assert.DoesNotContain(Expression, actual.System);
        if (learnFacts)
        {
            Assert.Contains("用户不喜欢红茶", actual.System);
            Assert.Contains("用户喜欢咖啡", actual.System);
        }
        else
        {
            Assert.DoesNotContain("可更正的用户历史事实", actual.System);
            Assert.Empty(await f.Database.LongTerm.ListAsync(MemoryScope.ForCharacter(f.CharacterId), Token));
        }
        if (version == 2)
        {
            Assert.Contains(Overlay, actual.System);
            var deps = await f.Dependencies(recalled.User);
            Assert.DoesNotContain(deps, x => x.Kind is "cognition" or "feedback");
            Assert.DoesNotContain(deps, x => x.Kind == "message" && (x.Id == wrong.Assistant.Id.ToString() || x.Id == expression.Assistant.Id.ToString()));
            Assert.Contains(deps, x => x.Kind == "message" && x.Id == recalled.User.ToString());
            Assert.Contains(deps, x => x.Kind == "overlay");
            if (learnFacts) Assert.Equal(2, deps.Count(x => x.Kind == "memory"));
            Assert.Contains((await f.Cognitions()).Items, x => x.Text.StartsWith(Belief, StringComparison.Ordinal) && x.Status == "active");
            Assert.Contains((await f.Snapshot()).Experiences, x => x.MessageId == expression.Assistant.Id && x.Status == "active");
        }
        using var history = await f.Http.GetAsync($"api/v1/conversations/{f.Room}/messages?limit=100", Token);
        history.EnsureSuccessStatusCode();
        var historyJson = await history.Content.ReadAsStringAsync(Token);
        using var parsed = JsonDocument.Parse(historyJson);
        Assert.Contains(OldAnswer, parsed.RootElement.ToString());
        Assert.Contains(await f.Messages(), x => x.Id == wrong.Assistant.Id && x.Content == OldAnswer);
        await f.Round("继续说说你刚才的迟疑。");
        // V1 has no persisted typed cognition. Its latest scene is the recall round,
        // while the old delivered answer still remains available to ordinary history.
        if (version == 2) Assert.Contains(Belief, f.Requests.Last().System);
        Assert.Contains(OldAnswer, f.Requests.Last().System);
        if (version == 2) Assert.Contains(Expression, f.Requests.Last().System);
    }

    [Theory]
    [InlineData("你记得我现在喜欢和不喜欢什么吗？", true)]
    [InlineData("你还记得我喜欢什么茶吗？", true)]
    [InlineData("我不喜欢什么茶？", true)]
    [InlineData("我住哪里？", true)]
    [InlineData("你记得我的名字是什么吗？", true)]
    [InlineData("你喜欢什么茶？", false)]
    [InlineData("角色喜欢什么茶？", false)]
    [InlineData("如果我喜欢什么茶，你会怎么说？", false)]
    [InlineData("假设我喜欢什么茶呢？", false)]
    [InlineData("“我喜欢什么茶？”", false)]
    [InlineData("朋友问我喜欢什么茶。", false)]
    [InlineData("我喜欢什么茶？\n这是小说角色的台词。", false)]
    [InlineData("我不是问我喜欢什么茶？", false)]
    [InlineData("我不想知道我喜欢什么茶。", false)]
    [InlineData("继续说说你刚才的迟疑。", false)]
    [InlineData(null, false)]
    public void Own_fact_context_gate_reuses_the_conservative_whole_question_grammar(string? question, bool expected)
        => Assert.Equal(expected, MemoryQueryService.IsExplicitOwnFactRecall(question));

    private sealed record Captured(string System, string Current);
    private sealed record Dependency(string Kind, string Id);
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-own-recall-" + Guid.NewGuid().ToString("N"));
        private WebApplication _provider = null!, _app = null!;
        private int _version;
        private bool _belief, _expression;
        public HttpClient Http { get; private set; } = null!;
        public ConcurrentQueue<Captured> Requests { get; } = new();
        public string Room { get; private set; } = "";
        public string CharacterId { get; private set; } = "";
        public MemoryDatabase Database => _app.Services.GetRequiredService<MemoryDatabase>();
        public static async Task<Fixture> Create(int version)
        {
            var f = new Fixture { _version = version };
            try
            {
                var provider = WebApplication.CreateSlimBuilder(); provider.WebHost.UseUrls("http://127.0.0.1:0"); provider.Logging.ClearProviders();
                f._provider = provider.Build(); f._provider.MapPost("/v1/chat/completions", f.Respond); await f._provider.StartAsync(Token);
                f._app = await BackendApplication.BuildAsync(configure: builder => {
                    builder.Configuration["Pry:DataDirectory"] = f._root; builder.Configuration["Pry:ModelsDirectory"] = Path.Combine(f._root, "models");
                    builder.Configuration["Pry:Url"] = "http://127.0.0.1:0"; builder.Configuration["Pry:ReplyEngine"] = "narrator";
                    builder.Configuration["Pry:ExperimentalNarrator"] = "true"; builder.Configuration["Pry:NarrativeProposalVersion"] = version.ToString();
                    builder.Logging.ClearProviders(); }, token: Token);
                await f._app.StartAsync(Token); f.Http = f._app.CreateBackendHttpClient();
                using var saved = await f.Http.PostAsJsonAsync("api/v1/characters", new SaveCharacterRequest(
                    "隔离角色", "隔离角色", "合成用户", "合成Canon锚点", "平静", "简短", [], [], null,
                    "", CharacterPromptMode.Structured, "", null, false, null), Token);
                saved.EnsureSuccessStatusCode();
                using var character = await JsonDocument.ParseAsync(await saved.Content.ReadAsStreamAsync(Token), cancellationToken: Token);
                f.CharacterId = character.RootElement.GetProperty("id").GetString()!;
                var runtime = f._app.Services.GetRequiredService<BackendRuntime>();
                var endpoint = f._provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with {
                    ActiveModelId = "recall-model", ActiveVisionModelId = null, ActiveEmbeddingModelId = null, ExplicitExpressionFeedback = true,
                    CustomModels = [new ModelProfile { Id = "recall-model", DisplayName = "synthetic", ModelName = "synthetic", Provider = "openai-compatible",
                        BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 1024 }],
                    TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10, EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1,
                        TypingStyle = new() { MinDelayMs = 5, MaxDelayMs = 5 } }
                }, Token);
                using var room = await f.Http.PostAsJsonAsync("api/v1/conversations", new CreateConversationRequest(f.CharacterId), Token);
                room.EnsureSuccessStatusCode(); f.Room = (await room.Content.ReadFromJsonAsync<ConversationRoom>(Token))!.Id;
                return f;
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
            var prose = _belief ? Belief + "她说：「" + OldAnswer + "」" : "她说：「" + (_expression ? Expression : "收到。") + "」";
            var seqs = Regex.Matches(current, @"\[seq=(\d+)\]").Select(x => long.Parse(x.Groups[1].Value)).Distinct().ToArray();
            var output = _version == 2 ? JsonSerializer.Serialize(new { version = 2, prose, mode = "immediate", perceivedSeqs = seqs,
                cognitions = _belief ? new[] { new { kind = "CharacterBelief", quote = Belief } } : [],
                changes = new[] { new { domain = "scene", text = Overlay } }, intentions = Array.Empty<object>() })
                : JsonSerializer.Serialize(new { prose, mode = "immediate", perceivedSeqs = seqs });
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        }
        public async Task<(long User, ChatMessage Assistant)> Round(string text, bool belief = false, bool expression = false)
        {
            _belief = belief; _expression = expression;
            var sessions = _app.Services.GetRequiredService<ConversationSessionService>();
            using var response = await Http.PostAsJsonAsync($"api/v1/conversations/{Room}/turns", new SubmitTurnRequest(text, Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode); var id = (await response.Content.ReadFromJsonAsync<SubmitTurnResponse>(Token))!.MessageId;
            ChatMessage? assistant = null;
            await Wait(async () => {
                assistant = (await Messages()).FirstOrDefault(x => x.Id > id && x.Role == ChatRole.Assistant);
                return assistant is not null && !sessions.HasActiveTurnsIn(Room);
            });
            return (id, assistant!);
        }
        public async Task<MemoryEntry> WaitForFact(string summary)
        {
            MemoryEntry? memory = null;
            await Wait(async () => { memory = (await Database.LongTerm.ListAsync(MemoryScope.ForCharacter(CharacterId), Token))
                .FirstOrDefault(x => x.Status == "active" && x.Record.Summary == summary); return memory is not null; });
            return memory!;
        }
        public async Task<NarrativeContinuityResponse> Snapshot() => (await Http.GetFromJsonAsync<NarrativeContinuityResponse>($"api/v1/characters/{CharacterId}/narrative-continuity", Token))!;
        public async Task<NarrativeCognitionPageResponse> Cognitions() => (await Http.GetFromJsonAsync<NarrativeCognitionPageResponse>($"api/v1/characters/{CharacterId}/narrative-cognitions", Token))!;
        public async Task Feedback(long message)
        {
            var route = $"api/v1/conversations/{Room}/messages/{message}/expression-feedback";
            var current = (await Http.GetFromJsonAsync<NarrativeFeedbackStateResponse>(route, Token))!; Assert.True(current.Eligible);
            using var response = await Http.PostAsJsonAsync(route, new ExpressionFeedbackRequest(true, Guid.NewGuid().ToString("N"), current.Revision), Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
        }
        public async Task<IReadOnlyList<Dependency>> Dependencies(long input)
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(_root, "memory.db")};Mode=ReadOnly;Pooling=False");
            await connection.OpenAsync(Token); await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT d.source_kind,d.source_id FROM narrative_dependencies d JOIN narrative_input_messages i ON i.commit_id=d.commit_id
                WHERE i.message_id=$input
                """;
            cmd.Parameters.AddWithValue("$input", input.ToString());
            var result = new List<Dependency>(); await using var reader = await cmd.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token)) result.Add(new(reader.GetString(0), reader.GetString(1)));
            return result;
        }
        public Task<IReadOnlyList<ChatMessage>> Messages() => Database.GetRecentMessagesAsync(Room, 40, Token);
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
