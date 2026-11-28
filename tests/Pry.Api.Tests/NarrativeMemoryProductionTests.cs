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
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

// MEM-01 production evidence: no manual Enqueue/Claim/Complete/ProcessOne calls.
public sealed class NarrativeMemoryProductionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Narrator_learns_real_user_fact_and_retrieves_after_restart_without_importing_fiction_or_other_character_data()
    {
        await using var host = await Fixture.CreateAsync(Token);
        var other = await host.CreateCharacterAsync(Token);
        var manual = await host.ManualAsync(host.CharacterId, "用户喜欢红茶", "manual-kept", Token);
        await host.ManualAsync(other, "用户喜欢乌龙茶", "", Token);
        var input = await host.RoundAsync("source", host.CharacterId, "我喜欢咖啡。", Token);
        var learned = await host.WaitForFactAsync("用户喜欢咖啡", Token);
        Assert.Equal(input, learned.Record.SourceMessageId);
        Assert.Equal(new MemoryEvidence(input, "source", "我喜欢咖啡。"), Assert.Single(learned.Evidence));
        Assert.Equal("extraction", learned.Origin);
        Assert.DoesNotContain(await host.RowsAsync(Token), x => x.Record.Summary.Contains("榴莲", StringComparison.Ordinal));
        // This unrelated private text must stay in its source room rather than becoming cross-room context.
        await host.RoundAsync("source", host.CharacterId, "PRIVATE-SHORT-HISTORY-ONLY", Token);
        await host.RestartAsync(Token);
        var persisted = await host.RowsAsync(Token);
        Assert.Equal(input, Assert.Single(persisted, x => x.Record.Id == learned.Record.Id).Record.SourceMessageId);
        Assert.Equal("manual", Assert.Single(persisted, x => x.Record.Id == manual).Origin);
        await host.RoundAsync("fresh", host.CharacterId, "聊聊咖啡和红茶和乌龙茶和榴莲。", Token);
        var prompt = host.Prompts.Last();
        Assert.Contains("用户喜欢咖啡", prompt);
        Assert.Contains("用户喜欢红茶", prompt);
        Assert.DoesNotContain("用户喜欢乌龙茶", prompt);
        Assert.DoesNotContain("用户喜欢榴莲", prompt);
        Assert.DoesNotContain("PRIVATE-SHORT-HISTORY-ONLY", prompt);
        Assert.DoesNotContain("manual-kept", prompt); // tags are retrieval metadata, never model instructions.
        await host.RoundAsync("other-character", other, "聊聊咖啡和红茶和乌龙茶。", Token);
        var otherPrompt = host.Prompts.Last();
        Assert.Contains("用户喜欢乌龙茶", otherPrompt);
        Assert.DoesNotContain("用户喜欢咖啡", otherPrompt);
        Assert.DoesNotContain("用户喜欢红茶", otherPrompt);
    }

    [Fact]
    public async Task Real_user_correction_supersedes_old_fact_and_new_room_receives_only_the_current_assertion()
    {
        await using var host = await Fixture.CreateAsync(Token);
        await host.RoundAsync("original", host.CharacterId, "我住在上海。", Token);
        await host.WaitForFactAsync("用户住在上海", Token);
        var previousRevision = await host.MemoryRevisionAsync(Token);
        var correction = await host.RoundAsync("correction", host.CharacterId, "更正，我住在杭州。", Token);
        var current = await host.WaitForFactAsync("用户住在杭州", Token);
        Assert.Equal(correction, current.Record.SourceMessageId);
        Assert.Equal("correction", current.Origin);
        Assert.True(await host.MemoryRevisionAsync(Token) > previousRevision,
            "A real background correction must fence contexts that still contain the superseded assertion.");
        var rows = await host.RowsAsync(Token);
        Assert.Equal("superseded", Assert.Single(rows, x => x.Record.Summary == "用户住在上海").Status);
        await host.RoundAsync("after-correction", host.CharacterId, "上海和杭州的住处呢？", Token);
        var prompt = host.Prompts.Last();
        Assert.Contains("用户住在杭州", prompt);
        Assert.DoesNotContain("用户住在上海", prompt);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Legal_silent_user_correction_is_learned_by_the_real_worker_without_assistant_or_feedback_and_survives_restart(int proposalVersion)
    {
        await using var host=await Fixture.CreateAsync(Token,proposalVersion:proposalVersion);
        await host.RoundAsync("before-silence",host.CharacterId,"我喜欢红茶。你刚才在整理什么？",Token);
        var previous=await host.WaitForFactAsync("用户喜欢红茶",Token);
        host.Mode="silence";host.Prose="她继续安静整理画具，暂时没有开口。";
        const string text="更正一下，我现在不喜欢红茶，喜欢咖啡。你记住了吗？";
        var source=await host.SilentRoundAsync("silent-correction",host.CharacterId,text,Token);
        Assert.Equal(1,await host.CountAsync("SELECT COUNT(*) FROM memory_candidates WHERE conversation_id='silent-correction'",Token));
        var negative=await host.WaitForFactAsync("用户不喜欢红茶",Token);
        var coffee=await host.WaitForFactAsync("用户喜欢咖啡",Token);
        Assert.All(new[]{negative,coffee},entry=>
        {
            Assert.Equal(source,entry.Record.SourceMessageId);Assert.Equal("correction",entry.Origin);
            Assert.Equal(new MemoryEvidence(source,"silent-correction","更正一下，我现在不喜欢红茶，喜欢咖啡。"),Assert.Single(entry.Evidence));
        });
        Assert.Equal("superseded",Assert.Single(await host.RowsAsync(Token),x=>x.Record.Id==previous.Record.Id).Status);
        Assert.DoesNotContain(await host.HistoryAsync("silent-correction",Token),x=>x.Role==ChatRole.Assistant);
        Assert.Equal(0,await host.CountAsync("SELECT COUNT(*) FROM narrative_feedback",Token));
        Assert.Equal(0,await host.CountAsync("SELECT COUNT(*) FROM narrative_experience",Token));
        await host.RestartAsync(Token);
        Assert.Equal(1,await host.CountAsync("SELECT COUNT(*) FROM memory_candidates WHERE conversation_id='silent-correction'",Token));
        Assert.Equal(source,Assert.Single(await host.RowsAsync(Token),x=>x.Record.Id==coffee.Record.Id).Record.SourceMessageId);
        host.Mode="immediate";host.Prose="她平静说：「收到。」";
        await host.RoundAsync("after-silent-restart",host.CharacterId,"咖啡和红茶呢？",Token);
        Assert.Contains("用户不喜欢红茶",host.Prompts.Last());Assert.Contains("用户喜欢咖啡",host.Prompts.Last());
        Assert.DoesNotContain("用户喜欢红茶",host.Prompts.Last());
        Assert.Equal(0,await host.CountAsync("SELECT COUNT(*) FROM narrative_feedback",Token));
        Assert.Equal(0,await host.CountAsync("SELECT COUNT(*) FROM narrative_experience",Token));
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("cancelled")]
    public async Task Rejected_or_cancelled_foreground_input_cannot_use_the_silent_completion_hook_to_learn_a_new_fact(string failure)
    {
        await using var host=await Fixture.CreateAsync(Token,proposalVersion:2);
        await host.RoundAsync("existing-fact",host.CharacterId,"我喜欢红茶。",Token);
        await host.WaitForFactAsync("用户喜欢红茶",Token);
        if(failure=="malformed")
        {
            host.Mode="malformed";
            await host.SubmitOnlyAsync("not-accepted",host.CharacterId,"更正一下，我现在不喜欢红茶，喜欢咖啡。你记住了吗？",Token);
        }
        else
        {
            var hold=host.HoldNextResponse();
            try
            {
                await host.SubmitOnlyAsync("not-accepted",host.CharacterId,"更正一下，我现在不喜欢红茶，喜欢咖啡。你记住了吗？",Token);
                await hold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10),Token);
                using var cancelled=await host.Http.PostAsync("api/v1/conversations/not-accepted/turns/cancel",null,Token);
                Assert.Equal(HttpStatusCode.Accepted,cancelled.StatusCode);
            }
            finally{hold.Release.TrySetResult();}
        }
        await host.WaitForTerminalAsync("not-accepted",Token);
        Assert.Equal(0,await host.CountAsync("SELECT COUNT(*) FROM memory_candidates WHERE conversation_id='not-accepted'",Token));
        Assert.DoesNotContain(await host.HistoryAsync("not-accepted",Token),x=>x.Role==ChatRole.Assistant);
        // A later real high-signal delivery proves the hosted worker had a chance to process every earlier queued job.
        host.Mode="immediate";
        await host.RoundAsync("worker-observer",host.CharacterId,"我叫合成观察者。",Token);
        await host.WaitForFactAsync("用户叫合成观察者",Token);
        var rows=await host.RowsAsync(Token);
        Assert.Single(rows,x=>x.Record.Summary=="用户喜欢红茶"&&x.Status=="active");
        Assert.DoesNotContain(rows,x=>x.Record.Summary is "用户不喜欢红茶" or "用户喜欢咖啡");
        Assert.Equal(0,await host.CountAsync("SELECT COUNT(*) FROM narrative_feedback",Token));
        Assert.Equal(0,await host.CountAsync("SELECT COUNT(*) FROM narrative_experience",Token));
    }

    [Fact]
    public async Task Record_deletion_confirm_keep_and_explicit_forgetting_preserve_distinct_production_semantics()
    {
        await using var host = await Fixture.CreateAsync(Token);
        var input = await host.RoundAsync("record", host.CharacterId, "我喜欢咖啡。", Token);
        var learned = await host.WaitForFactAsync("用户喜欢咖啡", Token);
        using (var deleted = await host.Http.DeleteAsync($"api/v1/conversations/record/messages/{input}", Token))
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        var orphan = Assert.Single(await host.RowsAsync(Token), x => x.Record.Id == learned.Record.Id);
        Assert.Equal("orphaned", orphan.Status);
        Assert.Empty(orphan.Evidence);
        await host.RoundAsync("after-record-delete", host.CharacterId, "咖啡呢？", Token);
        Assert.DoesNotContain("用户喜欢咖啡", host.Prompts.Last());
        using (var confirmed = await host.Http.PostAsync(
            $"api/v1/memories/{learned.Record.Id}/confirm-keep?characterId={Uri.EscapeDataString(host.CharacterId)}", null, Token))
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var kept = Assert.Single(await host.RowsAsync(Token), x => x.Record.Id == learned.Record.Id);
        Assert.Equal("manual", kept.Origin);
        Assert.Empty(kept.Evidence);
        await host.RoundAsync("after-confirm", host.CharacterId, "咖啡呢？", Token);
        Assert.Contains("用户喜欢咖啡", host.Prompts.Last());
        using (var forgotten = await host.Http.DeleteAsync(
            $"api/v1/memories/{learned.Record.Id}?characterId={Uri.EscapeDataString(host.CharacterId)}", Token))
            Assert.Equal(HttpStatusCode.NoContent, forgotten.StatusCode);
        await host.RoundAsync("restated-after-forget", host.CharacterId, "我喜欢咖啡。", Token);
        // Wait through a real consolidation wake; a suppressed fact must not be rediscovered automatically.
        await host.WaitForSucceededJobAsync("restated-after-forget", Token);
        Assert.DoesNotContain(await host.RowsAsync(Token), x => x.Record.Summary == "用户喜欢咖啡");
        await host.RestartAsync(Token);
        await host.RoundAsync("after-forget-restart", host.CharacterId, "咖啡呢？", Token);
        Assert.DoesNotContain("用户喜欢咖啡", host.Prompts.Last());
    }

    [Theory]
    [InlineData("narrator")]
    [InlineData("legacy")]
    public async Task Explicit_forgetting_while_provider_is_in_flight_rejects_the_old_memory_based_proposal(string replyEngine)
    {
        await using var host = await Fixture.CreateAsync(Token, replyEngine: replyEngine);
        var memory = await host.ManualAsync(host.CharacterId, "用户喜欢咖啡", "", Token);
        var hold = host.HoldNextResponse();
        try
        {
            await host.SubmitOnlyAsync("forget-during-model", host.CharacterId, "咖啡呢？", Token);
            await hold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Contains("用户喜欢咖啡", host.Prompts.Last());
            using var forgotten = await host.Http.DeleteAsync(
                $"api/v1/memories/{memory}?characterId={Uri.EscapeDataString(host.CharacterId)}", Token);
            Assert.Equal(HttpStatusCode.NoContent, forgotten.StatusCode);
        }
        finally { hold.Release.TrySetResult(); }
        await host.WaitForTerminalAsync("forget-during-model", Token);
        Assert.DoesNotContain(await host.HistoryAsync("forget-during-model", Token), x => x.Role == ChatRole.Assistant);
        if (replyEngine == "narrator")
            Assert.Equal(0, await host.CountAsync("SELECT COUNT(*) FROM narrative_entries WHERE conversation_id='forget-during-model'", Token));
    }

    [Theory]
    [InlineData("narrator")]
    [InlineData("legacy")]
    public async Task Explicit_forgetting_after_prepare_is_rechecked_before_actual_history_delivery(string replyEngine)
    {
        await using var host = await Fixture.CreateAsync(Token, deliveryDelayMs: 2500, replyEngine: replyEngine);
        host.Prose = "她想起用户喜欢咖啡，然后说：「收到。」";
        var memory = await host.ManualAsync(host.CharacterId, "用户喜欢咖啡", "", Token);
        await host.SubmitOnlyAsync("forget-before-delivery", host.CharacterId, "咖啡呢？", Token);
        await host.WaitForPendingPlanAsync("forget-before-delivery", replyEngine == "narrator", Token);
        Assert.Contains("用户喜欢咖啡", host.Prompts.Last());
        Assert.DoesNotContain(await host.HistoryAsync("forget-before-delivery", Token), x => x.Role == ChatRole.Assistant);
        using var forgotten = await host.Http.DeleteAsync(
            $"api/v1/memories/{memory}?characterId={Uri.EscapeDataString(host.CharacterId)}", Token);
        Assert.Equal(HttpStatusCode.NoContent, forgotten.StatusCode);
        await host.WaitForTerminalAsync("forget-before-delivery", Token);
        Assert.DoesNotContain(await host.HistoryAsync("forget-before-delivery", Token), x => x.Role == ChatRole.Assistant);
        if (replyEngine == "narrator")
            Assert.Equal(0, await host.CountAsync("SELECT COUNT(*) FROM narrative_outbox WHERE conversation_id='forget-before-delivery' AND state=1", Token));
        await host.RoundAsync("forget-before-delivery", host.CharacterId, "今天做什么？", Token);
        Assert.DoesNotContain("用户喜欢咖啡", host.Prompts.Last());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-narrator-memory-" + Guid.NewGuid().ToString("N"));
        private readonly WebApplication _provider;
        private WebApplication _app = null!;
        private string _endpoint = "";
        private string _characterId = "";
        private int _deliveryDelayMs = 450;
        private string _replyEngine = "narrator";
        private int _proposalVersion=1;
        private ProviderHold? _nextHold;
        public HttpClient Http { get; private set; } = null!;
        public ConcurrentQueue<string> Prompts { get; } = new();
        public string Prose { get; set; } = "她想象用户喜欢榴莲，然后说：「收到。」";
        public string Mode { get; set; } = "immediate";
        private MemoryDatabase Database => _app.Services.GetRequiredService<MemoryDatabase>();
        public string CharacterId => _characterId;

        private Fixture(WebApplication provider) => _provider = provider;

        public sealed record ProviderHold(TaskCompletionSource Entered, TaskCompletionSource Release);
        public ProviderHold HoldNextResponse()
        {
            var hold = new ProviderHold(new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
            Assert.Null(Interlocked.CompareExchange(ref _nextHold, hold, null));
            return hold;
        }

        public static async Task<Fixture> CreateAsync(CancellationToken token, int deliveryDelayMs = 450, string replyEngine = "narrator",int proposalVersion=1)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var fixture = new Fixture(builder.Build());
            fixture._deliveryDelayMs = deliveryDelayMs;
            fixture._replyEngine = replyEngine;
            fixture._proposalVersion=proposalVersion;
            fixture._provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
            {
                using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                var messages = payload.RootElement.GetProperty("messages").EnumerateArray().ToArray();
                fixture.Prompts.Enqueue(string.Join("\n", messages.Where(x => x.GetProperty("role").GetString() == "system")
                    .Select(x => x.GetProperty("content").GetString())));
                var current = messages.Last(x => x.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
                var seqs = Regex.Matches(current, @"\[seq=(\d+)\]").Select(x => long.Parse(x.Groups[1].Value)).Distinct().ToArray();
                if (Interlocked.Exchange(ref fixture._nextHold, null) is { } hold)
                {
                    hold.Entered.TrySetResult();
                    await hold.Release.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                }
                // A fabricated character belief must never become a real user memory.
                var output = fixture.Mode=="malformed" ? "{broken" : fixture._replyEngine == "narrator"
                    ? fixture._proposalVersion==2
                        ? JsonSerializer.Serialize(new {version=2,prose=fixture.Prose,mode=fixture.Mode,perceivedSeqs=seqs,
                            cognitions=Array.Empty<object>(),changes=Array.Empty<object>(),intentions=Array.Empty<object>()})
                        : JsonSerializer.Serialize(new { prose = fixture.Prose, mode = fixture.Mode, perceivedSeqs = seqs })
                    : JsonSerializer.Serialize(new { messages = new[] { new { type = "text", content = "收到。" } } });
                var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
            });
            try
            {
                await fixture._provider.StartAsync(token);
                fixture._endpoint = fixture._provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                await fixture.StartAsync(token);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        private async Task StartAsync(CancellationToken token)
        {
            _app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = _root;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(_root, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Configuration["Pry:ReplyEngine"] = _replyEngine;
                host.Configuration["Pry:ExperimentalNarrator"] = "true";
                host.Configuration["Pry:NarrativeProposalVersion"]=_proposalVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
                host.Logging.ClearProviders();
            }, token: token);
            await _app.StartAsync(token);
            Http = _app.CreateBackendHttpClient();
            var runtime = _app.Services.GetRequiredService<BackendRuntime>();
            if (_characterId.Length == 0) _characterId = runtime.Characters[0].Id;
            await ConfigureModelAsync(token);
        }

        private async Task ConfigureModelAsync(CancellationToken token)
        {
            var runtime = _app.Services.GetRequiredService<BackendRuntime>();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ActiveModelId = "test", ActiveVisionModelId = null, ActiveEmbeddingModelId = null,
                CustomModels = [new ModelProfile { Id = "test", DisplayName = "test", ModelName = "test",
                    Provider = "openai-compatible", BaseUrl = _endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512 }],
                TurnTakingOverride = new TurnTakingSettings { DebounceMs = 1, MaxPendingMs = 10,
                    EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1,
                    TypingStyle = new() { MinDelayMs = _deliveryDelayMs, MaxDelayMs = _deliveryDelayMs } }
            }, token);
        }

        public async Task RestartAsync(CancellationToken token)
        {
            Http.Dispose();
            await _app.StopAsync(token);
            await _app.DisposeAsync();
            await StartAsync(token);
        }

        public Task<IReadOnlyList<MemoryEntry>> RowsAsync(CancellationToken token) =>
            Database.LongTerm.ListAsync(MemoryScope.ForCharacter(CharacterId), token);

        public Task<long> MemoryRevisionAsync(CancellationToken token) =>
            Database.LongTerm.RevisionAsync(MemoryScope.ForCharacter(CharacterId), token);

        public async Task<MemoryEntry> WaitForFactAsync(string summary, CancellationToken token)
        {
            var rows = await RowsAsync(token);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!rows.Any(x => x.Record.Summary == summary && x.Status == "active") && DateTime.UtcNow < deadline)
            {
                await Task.Delay(75, token);
                rows = await RowsAsync(token);
            }
            return Assert.Single(rows, x => x.Record.Summary == summary && x.Status == "active");
        }

        public async Task<long> RoundAsync(string room, string character, string text, CancellationToken token)
        {
            await Database.EnsureConversationAsync(room, character, token);
            var sessions = _app.Services.GetRequiredService<ConversationSessionService>();
            var before = (await sessions.GetRuntimeStateAsync(room, token)).RecentTurns.Select(x => x.TurnId).DefaultIfEmpty().Max();
            using var response = await Http.PostAsJsonAsync($"api/v1/conversations/{room}/turns", new SubmitTurnRequest(text, Immediate: true), token);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var receipt = (await response.Content.ReadFromJsonAsync<SubmitTurnResponse>(token))!;
            var state = await sessions.GetRuntimeStateAsync(room, token);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!state.RecentTurns.Any(x => x.TurnId > before && x.CompletedAt.HasValue) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, token);
                state = await sessions.GetRuntimeStateAsync(room, token);
            }
            Assert.Equal(_replyEngine, state.ReplyEngine);
            var terminal = Assert.Single(state.RecentTurns, x => x.TurnId > before && x.CompletedAt.HasValue);
            Assert.True(terminal.Outcome == "Completed", JsonSerializer.Serialize(terminal));
            Assert.Contains(await Database.GetRecentMessagesAsync(room, 20, token), x => x.Role == ChatRole.Assistant && x.Content == "收到。");
            return receipt.MessageId;
        }

        public async Task<long> SubmitOnlyAsync(string room, string character, string text, CancellationToken token)
        {
            await Database.EnsureConversationAsync(room, character, token);
            using var response = await Http.PostAsJsonAsync($"api/v1/conversations/{room}/turns", new SubmitTurnRequest(text, Immediate: true), token);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<SubmitTurnResponse>(token))!.MessageId;
        }

        public async Task<long> SilentRoundAsync(string room,string character,string text,CancellationToken token)
        {
            var id=await SubmitOnlyAsync(room,character,text,token);await WaitForTerminalAsync(room,token);
            var state=await _app.Services.GetRequiredService<ConversationSessionService>().GetRuntimeStateAsync(room,token);
            Assert.Equal("DoNothing",Assert.Single(state.RecentTurns,x=>x.CompletedAt.HasValue).Outcome);
            Assert.DoesNotContain(await HistoryAsync(room,token),x=>x.Role==ChatRole.Assistant);return id;
        }

        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(string room, CancellationToken token) =>
            Database.GetRecentMessagesAsync(room, 20, token);

        public async Task WaitForTerminalAsync(string room, CancellationToken token)
        {
            var sessions = _app.Services.GetRequiredService<ConversationSessionService>();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var state = await sessions.GetRuntimeStateAsync(room, token);
            while (!state.RecentTurns.Any(x => x.CompletedAt.HasValue) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, token);
                state = await sessions.GetRuntimeStateAsync(room, token);
            }
            Assert.Contains(state.RecentTurns, x => x.CompletedAt.HasValue);
        }

        public async Task WaitForPendingPlanAsync(string room, bool narrative, CancellationToken token)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var sql = narrative
                ? "SELECT COUNT(*) FROM narrative_outbox WHERE conversation_id='" + room + "' AND state=0"
                : "SELECT COUNT(*) FROM planned_messages p JOIN reply_plans r ON r.id=p.reply_plan_id WHERE r.conversation_id='" + room + "' AND p.state='pending' AND r.status='open'";
            while (await CountAsync(sql, token) != 1 && DateTime.UtcNow < deadline) await Task.Delay(10, token);
            Assert.Equal(1, await CountAsync(sql, token));
        }

        public async Task<long> CountAsync(string sql, CancellationToken token)
        {
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "memory.db")};Pooling=False");
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync(token));
        }

        public async Task<long> ManualAsync(string character, string summary, string tags, CancellationToken token)
        {
            using var response = await Http.PostAsJsonAsync("api/v1/memories", new CreateMemoryRequest(character, "preference", summary, tags, .8), token);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<MemoryRecord>(token))!.Id;
        }

        public async Task<string> CreateCharacterAsync(CancellationToken token)
        {
            using var response = await Http.PostAsJsonAsync("api/v1/characters", new SaveCharacterRequest(
                "隔离角色", "隔离角色", "合成用户", "合成第二角色", "平静", "简短", [], [], null,
                "", CharacterPromptMode.Structured, "", null, false, null), token);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            var id = body.RootElement.GetProperty("id").GetString()!;
            // Character save reloads persisted preferences. Restore this fixture's in-memory local SSE profile.
            await ConfigureModelAsync(token);
            return id;
        }

        public async Task WaitForSucceededJobAsync(string room, CancellationToken token)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            string? state;
            do
            {
                await Task.Delay(75, token);
                await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "memory.db")};Pooling=False");
                await connection.OpenAsync(token);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT state FROM memory_candidates WHERE conversation_id=$c ORDER BY id DESC LIMIT 1";
                command.Parameters.AddWithValue("$c", room);
                state = await command.ExecuteScalarAsync(token) as string;
            } while (state != "succeeded" && DateTime.UtcNow < deadline);
            Assert.Equal("succeeded", state);
        }

        public async ValueTask DisposeAsync()
        {
            Http?.Dispose();
            if (_app is not null)
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }
            await _provider.StopAsync();
            await _provider.DisposeAsync();
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(_root, "memory.db"), _root);
        }
    }
}
