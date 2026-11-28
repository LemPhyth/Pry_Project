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
using Pry.Core.Configuration;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

/// <summary>
/// 显式表达反馈端点在 Narrator v2 真宿主上的完整 HTTP 往返契约测试：
/// 开关关闭 → 403；无效编号 → 400；无有效投递归属 → 409；真实 Narrator 投递 → 200 记录并可读取与撤回。
/// </summary>
public sealed class ExpressionFeedbackEndpointTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Route(string conversationId, long messageId) =>
        $"api/v1/conversations/{conversationId}/messages/{messageId}/expression-feedback";

    private static async Task<(WebApplication app, string directory)> StartAsync(bool advancedSwitch, string? endpoint = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"pry-expression-feedback-endpoint-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        if (advancedSwitch)
            await JsonConfiguration.SaveAsync(Path.Combine(directory, "preferences.json"),
                new UserPreferences { ExplicitExpressionFeedback = true }, Token);
        var app = await BackendApplication.BuildAsync(configure: builder =>
        {
            builder.Configuration["Pry:DataDirectory"] = directory;
            builder.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
            builder.Configuration["Pry:Url"] = "http://127.0.0.1:0";
            builder.Logging.ClearProviders();
        }, token: Token);
        await app.StartAsync(Token);
        if (endpoint is not null)
        {
            var runtime = app.Services.GetRequiredService<BackendRuntime>();
            await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
            {
                ExplicitExpressionFeedback = advancedSwitch,
                ActiveModelId = "fb-model",
                ActiveVisionModelId = null,
                CustomModels = [new ModelProfile
                {
                    Id = "fb-model", DisplayName = "fb-model", ModelName = "fb-model",
                    Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 16384, MaxOutputTokens = 512
                }],
                TurnTakingOverride = new TurnTakingSettings
                {
                    DebounceMs = 1, MaxPendingMs = 10, EnableListeningSignals = false, MinReplyMessages = 1, MaxReplyMessages = 1
                }
            }, Token);
        }
        return (app, directory);
    }

    private static async Task CleanupAsync(WebApplication app, string directory)
    {
        await app.StopAsync(Token);
        await app.DisposeAsync();
        SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
    }

    private static async Task<string> BodyAsync(HttpResponseMessage response) =>
        await response.Content.ReadAsStringAsync(Token);

    [Fact]
    public async Task A_disabled_switch_answers_before_the_ledger_is_even_consulted()
    {
        var (app, directory) = await StartAsync(false);
        try
        {
            using var http = app.CreateBackendHttpClient();
            using var response = await http.PostAsJsonAsync(Route("room", 4242),
                new ExpressionFeedbackRequest(true), Token);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var body = await BodyAsync(response);
            Assert.Contains(ExpressionFeedbackErrorCodes.Disabled, body);
            Assert.Contains("urn:pry:error:expression_feedback_disabled", body);
        }
        finally { await CleanupAsync(app, directory); }
    }

    [Fact]
    public async Task Each_way_a_reaction_can_be_refused_has_its_own_status_and_code()
    {
        var (app, directory) = await StartAsync(true);
        try
        {
            using var http = app.CreateBackendHttpClient();
            var database = app.Services.GetRequiredService<MemoryDatabase>();
            await database.EnsureConversationAsync("room", "card-endpoint", Token);
            var nonNarratorMessage = await database.AddMessageAsync("room", ChatRole.Assistant,
                "我嘞个，居然活过来了", null, Token);

            // 一、不存在或无 Narrator 投递记录的消息 → 409 not_attributable。
            using (var missing = await http.PostAsJsonAsync(Route("room", 987_654),
                new ExpressionFeedbackRequest(true), Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
                Assert.Contains(ExpressionFeedbackErrorCodes.NotAttributable, await BodyAsync(missing));
            }

            // 二、手工插入的助手消息没有有效 Narrator 投递凭据 → 409 not_attributable。
            using (var unattributable = await http.PostAsJsonAsync(Route("room", nonNarratorMessage),
                new ExpressionFeedbackRequest(true), Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, unattributable.StatusCode);
                Assert.Contains(ExpressionFeedbackErrorCodes.NotAttributable, await BodyAsync(unattributable));
            }

            // 三、非法消息编号 → 400 validation_error。
            using (var invalid = await http.PostAsJsonAsync(Route("room", 0),
                new ExpressionFeedbackRequest(true), Token))
            {
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                Assert.Contains("validation_error", await BodyAsync(invalid));
            }
        }
        finally { await CleanupAsync(app, directory); }
    }

    [Fact]
    public async Task An_approving_reaction_on_a_real_narrator_reply_records_reads_and_revokes()
    {
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        providerBuilder.Logging.ClearProviders();
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var current = payload.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
            var seqs = Regex.Matches(current, @"\[seq=(\d+)\]").Select(m => long.Parse(m.Groups[1].Value)).Distinct().ToArray();
            var output = JsonSerializer.Serialize(new
            {
                version = 2, prose = "她靠在窗边轻笑：「阳台上那盆薄荷长得正好呢。」", mode = "immediate",
                perceivedSeqs = seqs, cognitions = Array.Empty<object>(), changes = Array.Empty<object>(), intentions = Array.Empty<object>()
            });
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output }, finish_reason = "stop" } } });
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await provider.StartAsync(Token);
        var endpoint = provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        var (app, directory) = await StartAsync(true, endpoint);
        try
        {
            using var http = app.CreateBackendHttpClient();
            var database = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
            await database.EnsureConversationAsync("room-fb", characterId, Token);

            using var submit = await http.PostAsJsonAsync("api/v1/conversations/room-fb/turns",
                new SubmitTurnRequest("聊阳台的植物", Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

            var deadline = DateTime.UtcNow.AddSeconds(10);
            ChatMessage? delivered = null;
            while (DateTime.UtcNow < deadline)
            {
                delivered = (await database.GetRecentMessagesAsync("room-fb", 20, Token))
                    .FirstOrDefault(m => m.Role == ChatRole.Assistant);
                if (delivered is not null) break;
                await Task.Delay(25, Token);
            }
            Assert.NotNull(delivered);

            using var response = await http.PostAsJsonAsync(Route("room-fb", delivered!.Id),
                new ExpressionFeedbackRequest(true, ExpectedRevision: 0, IdempotencyKey: "fb-approve-1"), Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await BodyAsync(response);
            Assert.Contains(ExpressionFeedbackOutcomes.Recorded, body);
            Assert.Contains(delivered.Id.ToString(), body);

            var state = await http.GetFromJsonAsync<NarrativeFeedbackStateResponse>(Route("room-fb", delivered.Id), Token);
            Assert.NotNull(state);
            Assert.Equal("approved", state!.State);
            Assert.True(state.Revision >= 1);

            using var revokeRequest = new HttpRequestMessage(HttpMethod.Delete, Route("room-fb", delivered.Id))
            {
                Content = JsonContent.Create(new RevokeNarrativeFeedbackRequest(state.Revision, "revoke-key-1"))
            };
            using var revoked = await http.SendAsync(revokeRequest, Token);
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        }
        finally
        {
            await CleanupAsync(app, directory);
            await provider.StopAsync(Token);
        }
    }
}
