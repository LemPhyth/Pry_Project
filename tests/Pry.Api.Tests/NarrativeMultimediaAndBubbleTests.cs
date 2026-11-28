using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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

public sealed class NarrativeMultimediaAndBubbleTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task Native_vision_model_receives_image_attachment_on_attachment_only_turn()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pry-mm-native-" + Guid.NewGuid().ToString("N"));
        var sawImagePart = false;
        var seenText = "";
        await using var provider = await StartFakeProviderAsync((modelName, body) =>
        {
            var lastMessage = body.GetProperty("messages").EnumerateArray().Last();
            var content = lastMessage.GetProperty("content");
            if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    var type = part.GetProperty("type").GetString();
                    if (type == "image_url") sawImagePart = true;
                    if (type == "text") seenText = part.GetProperty("text").GetString() ?? "";
                }
            }
            var seqs = ExtractSeqs(seenText);
            return NarratorJson("她凑近看了看屏幕上的画面：「这张图我看到了！」", seqs);
        });
        try
        {
            await using var app = await StartAppAsync(directory, provider.Endpoint,
                [new ModelProfile
                {
                    Id = "mm-vision", DisplayName = "MM Vision", ModelName = "mm-vision",
                    Provider = "openai-compatible", BaseUrl = provider.Endpoint + "/v1",
                    ContextSize = 16384, MaxOutputTokens = 512,
                    Capabilities = new ModelCapabilities { Text = true, Vision = true }
                }],
                activeModelId: "mm-vision", activeVisionModelId: null, splitReplies: false);

            using var http = app.CreateBackendHttpClient();
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
            await db.EnsureConversationAsync("room-mm-native", characterId, Token);

            var mediaId = await UploadMediaAsync(http, "sample.png", "image/png", OnePixelPng);
            // Attachment-only turn (empty Content) must be accepted cleanly.
            using var submit = await http.PostAsJsonAsync("api/v1/conversations/room-mm-native/turns",
                new SubmitTurnRequest("", AttachmentIds: [mediaId], Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

            var assistant = await WaitForAssistantMessagesAsync(db, "room-mm-native", 1);
            Assert.True(sawImagePart);
            Assert.Contains("sample.png", seenText, StringComparison.Ordinal);
            Assert.Equal("这张图我看到了！", Assert.Single(assistant).Content);
            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
        }
    }

    [Fact]
    public async Task Vision_bridge_describes_image_and_passes_observation_to_text_narrator()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pry-mm-bridge-" + Guid.NewGuid().ToString("N"));
        var visionCalls = 0;
        var narratorPrompt = "";
        await using var provider = await StartFakeProviderAsync((modelName, body) =>
        {
            if (modelName == "vision-helper")
            {
                Interlocked.Increment(ref visionCalls);
                return "画面里有一只橘猫正趴在窗台晒太阳。";
            }
            narratorPrompt = body.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() ?? "";
            var seqs = ExtractSeqs(narratorPrompt);
            return NarratorJson("她笑弯了眼睛：「这只晒太阳的小橘猫好惬意呀。」", seqs);
        });
        try
        {
            await using var app = await StartAppAsync(directory, provider.Endpoint,
                [
                    new ModelProfile
                    {
                        Id = "text-main", DisplayName = "Text Main", ModelName = "text-main",
                        Provider = "openai-compatible", BaseUrl = provider.Endpoint + "/v1",
                        ContextSize = 16384, MaxOutputTokens = 512,
                        Capabilities = new ModelCapabilities { Text = true, Vision = false }
                    },
                    new ModelProfile
                    {
                        Id = "vision-helper", DisplayName = "Vision Helper", ModelName = "vision-helper",
                        Provider = "openai-compatible", BaseUrl = provider.Endpoint + "/v1",
                        ContextSize = 16384, MaxOutputTokens = 512,
                        Capabilities = new ModelCapabilities { Text = false, Vision = true }
                    }
                ],
                activeModelId: "text-main", activeVisionModelId: "vision-helper", splitReplies: false);

            using var http = app.CreateBackendHttpClient();
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
            await db.EnsureConversationAsync("room-mm-bridge", characterId, Token);

            var mediaId = await UploadMediaAsync(http, "cat.png", "image/png", OnePixelPng);
            using var submit = await http.PostAsJsonAsync("api/v1/conversations/room-mm-bridge/turns",
                new SubmitTurnRequest("你看这张照片", AttachmentIds: [mediaId], Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

            var assistant = await WaitForAssistantMessagesAsync(db, "room-mm-bridge", 1);
            Assert.Equal(1, visionCalls);
            Assert.Contains("[图片内容观察]", narratorPrompt, StringComparison.Ordinal);
            Assert.Contains("橘猫", narratorPrompt, StringComparison.Ordinal);
            Assert.Equal("这只晒太阳的小橘猫好惬意呀。", Assert.Single(assistant).Content);
            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
        }
    }

    [Fact]
    public async Task Text_attachment_and_inbound_sticker_are_extracted_into_narrator_event()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pry-mm-txt-" + Guid.NewGuid().ToString("N"));
        var seenEvents = new ConcurrentQueue<string>();
        await using var provider = await StartFakeProviderAsync((_, body) =>
        {
            var current = body.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() ?? "";
            seenEvents.Enqueue(current);
            var seqs = ExtractSeqs(current);
            return NarratorJson("她认真读完笔记并点点头：「清单我收下了。」", seqs);
        });
        try
        {
            await using var app = await StartAppAsync(directory, provider.Endpoint,
                [new ModelProfile
                {
                    Id = "text-only", DisplayName = "Text Only", ModelName = "text-only",
                    Provider = "openai-compatible", BaseUrl = provider.Endpoint + "/v1",
                    ContextSize = 16384, MaxOutputTokens = 512
                }],
                activeModelId: "text-only", activeVisionModelId: null, splitReplies: false);

            using var http = app.CreateBackendHttpClient();
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
            await db.EnsureConversationAsync("room-mm-txt", characterId, Token);

            var txtBytes = Encoding.UTF8.GetBytes("明日采购：青提、燕麦奶、手冲滤纸");
            var txtId = await UploadMediaAsync(http, "todo.txt", "text/plain", txtBytes);

            // Over-limit text accompanying an attachment must still be rejected by ContractValidation.
            using var overLimit = await http.PostAsJsonAsync("api/v1/conversations/room-mm-txt/turns",
                new SubmitTurnRequest(new string('字', ContractValidation.MessageContentMaxLength + 1), AttachmentIds: [txtId], Immediate: true), Token);
            Assert.Equal(HttpStatusCode.BadRequest, overLimit.StatusCode);

            // Valid attachment + sticker turn with empty text.
            using var submit = await http.PostAsJsonAsync("api/v1/conversations/room-mm-txt/turns",
                new SubmitTurnRequest("", StickerId: "wave_hello", AttachmentIds: [txtId], Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

            var assistant = await WaitForAssistantMessagesAsync(db, "room-mm-txt", 1);
            var eventText = Assert.Single(seenEvents);
            Assert.Contains("[表情：", eventText, StringComparison.Ordinal);
            Assert.Contains("todo.txt", eventText, StringComparison.Ordinal);
            Assert.Contains("手冲滤纸", eventText, StringComparison.Ordinal);
            Assert.Equal("清单我收下了。", Assert.Single(assistant).Content);
            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
        }
    }

    [Fact]
    public async Task SplitReplies_delivers_natural_multi_bubble_segments_verbatim()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pry-mm-bubble-" + Guid.NewGuid().ToString("N"));
        const string spoken = "先把今天最重要的几件事记下来吧。如果晚上下雨的话，记得把阳台上的衣服收进来！忙完这一阵子就早点休息，别熬太晚啦。";
        await using var provider = await StartFakeProviderAsync((_, body) =>
        {
            var current = body.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() ?? "";
            var seqs = ExtractSeqs(current);
            return NarratorJson($"她合上手里的本子，语气柔和地叮嘱道：「{spoken}」", seqs);
        });
        try
        {
            await using var app = await StartAppAsync(directory, provider.Endpoint,
                [new ModelProfile
                {
                    Id = "bubble-model", DisplayName = "Bubble Model", ModelName = "bubble-model",
                    Provider = "openai-compatible", BaseUrl = provider.Endpoint + "/v1",
                    ContextSize = 16384, MaxOutputTokens = 512
                }],
                activeModelId: "bubble-model", activeVisionModelId: null, splitReplies: true);

            using var http = app.CreateBackendHttpClient();
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
            await db.EnsureConversationAsync("room-bubbles", characterId, Token);

            using var submit = await http.PostAsJsonAsync("api/v1/conversations/room-bubbles/turns",
                new SubmitTurnRequest("帮我嘱咐一下今晚的事", Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

            var assistant = await WaitForAssistantMessagesAsync(db, "room-bubbles", 3);
            Assert.Equal(3, assistant.Count);
            Assert.Equal(spoken, string.Concat(assistant.Select(x => x.Content)));
            Assert.All(assistant, msg => Assert.False(string.IsNullOrWhiteSpace(msg.Content)));
            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(directory, "memory.db"), directory);
        }
    }

    private static async Task<string> UploadMediaAsync(HttpClient http, string fileName, string contentType, byte[] bytes)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(fileContent, "file", fileName);
        using var response = await http.PostAsync("api/v1/media", form, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var uploaded = await response.Content.ReadFromJsonAsync<MediaAssetResponse>(Token);
        return uploaded!.Id;
    }

    private static async Task<WebApplication> StartAppAsync(string directory, string endpoint,
        IReadOnlyList<ModelProfile> models, string activeModelId, string? activeVisionModelId, bool splitReplies)
    {
        var app = await BackendApplication.BuildAsync(configure: host =>
        {
            host.Configuration["Pry:DataDirectory"] = directory;
            host.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
            host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
            host.Logging.ClearProviders();
        }, token: Token);
        await app.StartAsync(Token);
        var runtime = app.Services.GetRequiredService<BackendRuntime>();
        await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
        {
            ActiveModelId = activeModelId,
            ActiveVisionModelId = activeVisionModelId,
            CustomModels = models,
            TurnTakingOverride = new TurnTakingSettings
            {
                DebounceMs = 1, MaxPendingMs = 10, EnableListeningSignals = false,
                SplitReplies = splitReplies, MinReplyMessages = 1, MaxReplyMessages = splitReplies ? 4 : 1,
                TypingStyle = new TypingStyle { MinDelayMs = 1, MaxDelayMs = 5 }
            }
        }, Token);
        return app;
    }

    private static async Task<IReadOnlyList<ChatMessage>> WaitForAssistantMessagesAsync(
        MemoryDatabase db, string conversationId, int expectedCount)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        IReadOnlyList<ChatMessage> assistant = [];
        while (DateTime.UtcNow < deadline)
        {
            var all = await db.GetRecentMessagesAsync(conversationId, 30, Token);
            assistant = all.Where(m => m.Role == ChatRole.Assistant).ToArray();
            if (assistant.Count >= expectedCount) return assistant;
            await Task.Delay(25, Token);
        }
        return assistant;
    }

    private static long[] ExtractSeqs(string text) =>
        Regex.Matches(text, @"\[seq=(\d+)\]").Select(m => long.Parse(m.Groups[1].Value)).Distinct().ToArray();

    private static string NarratorJson(string prose, long[] seqs) =>
        JsonSerializer.Serialize(new
        {
            version = 2, prose, mode = "immediate", perceivedSeqs = seqs,
            cognitions = Array.Empty<object>(), changes = Array.Empty<object>(), intentions = Array.Empty<object>()
        });

    private sealed class FakeProvider(WebApplication app, string endpoint) : IAsyncDisposable
    {
        public string Endpoint { get; } = endpoint;
        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private static async Task<FakeProvider> StartFakeProviderAsync(Func<string, JsonElement, string> respond)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var modelName = payload.RootElement.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "";
            var replyContent = respond(modelName, payload.RootElement);
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = replyContent }, finish_reason = "stop" } }
            });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await app.StartAsync(Token);
        var endpoint = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new FakeProvider(app, endpoint);
    }
}
