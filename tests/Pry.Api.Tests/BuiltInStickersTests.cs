using System.Net;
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
using Pry.Core.Configuration;
using Pry.Core.Expression;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class BuiltInStickersTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    [Fact]
    public async Task Default_built_in_pry_stickers_all_exist_load_cleanly_and_have_chinese_tags()
    {
        var stickersDir = Path.Combine(AppContext.BaseDirectory, "Resources", "Stickers");
        var manifestPath = Path.Combine(stickersDir, "manifest.json");
        var noticePath = Path.Combine(stickersDir, "STICKERS_NOTICE.md");
        Assert.True(File.Exists(manifestPath), $"Missing built-in sticker manifest at {manifestPath}");
        Assert.True(File.Exists(noticePath), $"Missing EmoteLab attribution notice at {noticePath}");
        Assert.Contains("EmoteLab", await File.ReadAllTextAsync(noticePath, Token), StringComparison.Ordinal);

        var tempUserDir = Path.Combine(Path.GetTempPath(), "pry-sticker-user-" + Guid.NewGuid().ToString("N"));
        try
        {
            var catalog = new StickerCatalog(manifestPath, tempUserDir);
            await catalog.LoadAsync(Token);

            Assert.Equal(54, catalog.All.Count);
            Assert.Equal(54, catalog.Enabled.Count);
            Assert.All(catalog.Enabled, sticker =>
            {
                Assert.Equal(StickerSource.BuiltIn, sticker.Source);
                Assert.False(string.IsNullOrWhiteSpace(sticker.Id));
                Assert.False(string.IsNullOrWhiteSpace(sticker.Name));
                Assert.NotEmpty(sticker.Emotions);
                Assert.True(File.Exists(sticker.FilePath), $"Sticker file missing: {sticker.FilePath}");
            });

            var lowBattery = catalog.Find("pry_low_battery");
            Assert.NotNull(lowBattery);
            Assert.Equal("低电量", lowBattery!.Name);
            Assert.Contains("疲惫", lowBattery.Emotions);
        }
        finally
        {
            try { Directory.Delete(tempUserDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StickerCatalog_auto_discovers_dropped_images_imports_custom_builtins_and_skips_missing_manifest_entries()
    {
        var root = Path.Combine(Path.GetTempPath(), "pry-sticker-auto-" + Guid.NewGuid().ToString("N"));
        var builtInDir = Path.Combine(root, "Resources", "Stickers");
        var userDir = Path.Combine(root, "user-stickers");
        var srcDir = Path.Combine(root, "incoming");
        Directory.CreateDirectory(builtInDir);
        Directory.CreateDirectory(srcDir);

        try
        {
            // Manifest references one missing file (should be skipped cleanly) and one valid file
            await File.WriteAllBytesAsync(Path.Combine(builtInDir, "present.png"), OnePixelPng, Token);
            await File.WriteAllTextAsync(Path.Combine(builtInDir, "manifest.json"), """
                [
                  { "id": "ghost_missing", "name": "缺失图", "file": "does_not_exist.png", "emotions": ["缺失"] },
                  { "id": "official_ok", "name": "官方图", "file": "present.png", "emotions": ["开心"] }
                ]
                """, Token);

            // Drop a brand-new Chinese-named image directly into builtInDir WITHOUT editing manifest.json
            await File.WriteAllBytesAsync(Path.Combine(builtInDir, "超开心.png"), OnePixelPng, Token);

            var catalog = new StickerCatalog(Path.Combine(builtInDir, "manifest.json"), userDir);
            await catalog.LoadAsync(Token);

            Assert.Null(catalog.Find("ghost_missing"));
            Assert.NotNull(catalog.Find("official_ok"));

            var autoDiscovered = catalog.All.FirstOrDefault(x => x.Name == "超开心");
            Assert.NotNull(autoDiscovered);
            Assert.Equal(StickerSource.BuiltIn, autoDiscovered!.Source);
            Assert.StartsWith(StickerCatalog.AutoBuiltInIdPrefix, autoDiscovered.Id, StringComparison.Ordinal);
            Assert.Contains("超开心", autoDiscovered.Emotions);

            // Deterministic ID across reloads
            var catalog2 = new StickerCatalog(Path.Combine(builtInDir, "manifest.json"), userDir);
            await catalog2.LoadAsync(Token);
            Assert.Equal(autoDiscovered.Id, catalog2.All.Single(x => x.Name == "超开心").Id);

            // Import user-added built-in sticker -> stored in builtin-custom.json, editable & removable
            var uploadPng = Path.Combine(srcDir, "摸鱼.png");
            await File.WriteAllBytesAsync(uploadPng, OnePixelPng, Token);
            var imported = await catalog.ImportBuiltInAsync(uploadPng, "摸鱼", ["摸鱼", "划水"], Token);
            Assert.Equal(StickerSource.BuiltIn, imported.Source);
            Assert.True(catalog.IsEditableBuiltIn(imported.Id));
            Assert.False(catalog.IsEditableBuiltIn("official_ok"));
            Assert.True(File.Exists(Path.Combine(builtInDir, "builtin-custom.json")));

            await catalog.UpdateUserAsync(imported.Id, "快乐摸鱼", ["摸鱼", "开心"], "topic", true, Token);
            await catalog.LoadAsync(Token);
            var reloaded = catalog.Find(imported.Id);
            Assert.NotNull(reloaded);
            Assert.Equal("快乐摸鱼", reloaded!.Name);
            Assert.Equal("topic", reloaded.InteractionRole);

            await catalog.RemoveUserAsync(imported.Id, Token);
            await catalog.LoadAsync(Token);
            Assert.Null(catalog.Find(imported.Id));
            // Official manifest entry stays intact
            Assert.NotNull(catalog.Find("official_ok"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Sending_built_in_sticker_sends_text_meaning_tags_only_and_never_sends_image_bytes_to_vision_model()
    {
        var root = Path.Combine(Path.GetTempPath(), "pry-sticker-llm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var rawRequestBodies = new List<string>();

        var fakeBuilder = WebApplication.CreateSlimBuilder();
        fakeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        fakeBuilder.Logging.ClearProviders();
        await using var fakeProvider = fakeBuilder.Build();
        fakeProvider.MapPost("/v1/chat/completions", async (HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync();
            rawRequestBodies.Add(raw);

            using var doc = JsonDocument.Parse(raw);
            var lastContent = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() ?? "";
            var seqs = Regex.Matches(lastContent, @"\[seq=(\d+)\]").Select(m => int.Parse(m.Groups[1].Value)).Distinct().ToArray();
            if (seqs.Length == 0) seqs = [1];

            var narratorPayload = JsonSerializer.Serialize(new
            {
                mode = "reply",
                ackSeqs = seqs,
                narrative = "普莱眨眨眼笑着说：「快去充电休息一会儿嘛！」",
                stateChanges = Array.Empty<object>(),
                knowledgeCandidates = Array.Empty<object>(),
                intents = Array.Empty<object>()
            });
            return Results.Json(new
            {
                id = "chatcmpl-sticker-test",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = narratorPayload }, finish_reason = "stop" } }
            });
        });

        await fakeProvider.StartAsync(Token);
        var endpoint = fakeProvider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        try
        {
            await JsonConfiguration.SaveAsync(Path.Combine(root, "preferences.json"), new UserPreferences
            {
                ActiveModelId = "vision-chat",
                ActiveVisionModelId = null,
                CustomModels =
                [
                    new ModelProfile
                    {
                        Id = "vision-chat",
                        DisplayName = "Vision Capable Chat",
                        ModelName = "vision-chat",
                        Provider = "openai-compatible",
                        BaseUrl = endpoint + "/v1",
                        ContextSize = 16384,
                        MaxOutputTokens = 512,
                        Capabilities = new ModelCapabilities(Text: true, Vision: true)
                    }
                ],
                TurnTakingOverride = new TurnTakingSettings
                {
                    SplitReplies = false
                }
            }, Token);

            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = root;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(root, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Logging.ClearProviders();
            }, token: Token);
            await app.StartAsync(Token);
            using var http = app.CreateBackendHttpClient();
            var client = new Pry.Client.PryBackendClient(http);

            // 1. Built-in info endpoint exposes EmoteLab attribution and 54 built-in stickers
            var info = await client.GetBuiltInStickersInfoAsync(Token);
            Assert.NotNull(info);
            Assert.Equal(54, info.BuiltInCount);
            Assert.Contains("EmoteLab", info.AttributionNotice, StringComparison.Ordinal);

            // 2. Reload endpoint refreshes cleanly through PryBackendClient
            var reloadedList = await client.ReloadStickersAsync(Token);
            Assert.Equal(54, reloadedList.Count);

            // 3. Send a built-in sticker ONLY to a vision-capable model -> text tag sent, ZERO image bytes sent!
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
            await db.EnsureConversationAsync("room-sticker-text-only", characterId, Token);

            using var submit = await http.PostAsJsonAsync("api/v1/conversations/room-sticker-text-only/turns",
                new SubmitTurnRequest("", StickerId: "pry_low_battery", Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTimeOffset.UtcNow < deadline && rawRequestBodies.Count == 0)
                await Task.Delay(40, Token);

            var sentJson = Assert.Single(rawRequestBodies);
            // Parse the messages array to inspect exact content (decoded from JSON unicode escapes)
            using var sentDoc = JsonDocument.Parse(sentJson);
            var combinedPrompt = string.Join("\n",
                sentDoc.RootElement.GetProperty("messages").EnumerateArray()
                    .Select(m => m.GetProperty("content").ValueKind == JsonValueKind.String
                        ? m.GetProperty("content").GetString() ?? ""
                        : m.GetProperty("content").GetRawText()));

            Assert.Contains("[表情：低电量（疲惫、没精神、电量不足、累瘫）]", combinedPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("image_url", sentJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("data:image", sentJson, StringComparison.OrdinalIgnoreCase);

            await app.StopAsync(Token);
        }
        finally
        {
            await fakeProvider.StopAsync(Token);
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(root, "memory.db"), root);
        }
    }

    [Fact]
    public async Task BuiltIn_packs_are_named_after_character_and_strictly_isolated_per_character()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pry-sticker-packs-{Guid.NewGuid():N}");
        var builtInDir = Path.Combine(root, "built-in");
        var userDir = Path.Combine(root, "user");
        var xiaoyaDir = Path.Combine(builtInDir, "小雅");
        Directory.CreateDirectory(builtInDir);
        Directory.CreateDirectory(xiaoyaDir);
        Directory.CreateDirectory(userDir);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(builtInDir, "pry_shy.png"), OnePixelPng, Token);
            await File.WriteAllBytesAsync(Path.Combine(xiaoyaDir, "开心.png"), OnePixelPng, Token);
            await File.WriteAllTextAsync(Path.Combine(builtInDir, "manifest.json"),
                """[{"id":"pry_shy","name":"害羞","file":"pry_shy.png","pack":"普莱","emotions":["害羞","脸红"],"enabled":true}]""",
                Token);

            var catalog = new StickerCatalog(Path.Combine(builtInDir, "manifest.json"), userDir);
            await catalog.LoadAsync(Token);

            Assert.Equal(["普莱", "小雅"], catalog.BuiltInPacks);

            var pry = new CharacterDefinition { Id = "c-pry", Name = "普莱", Identity = "id", Personality = "p", SpeechStyle = "s" };
            var xiaoya = new CharacterDefinition { Id = "c-xiaoya", Name = "小雅", Identity = "id", Personality = "p", SpeechStyle = "s" };
            var stranger = new CharacterDefinition { Id = "c-other", Name = "路人", Identity = "id", Personality = "p", SpeechStyle = "s" };

            var pryEligible = catalog.EligibleForCharacter(pry);
            Assert.Single(pryEligible);
            Assert.Equal("pry_shy", pryEligible[0].Id);

            var xiaoyaEligible = catalog.EligibleForCharacter(xiaoya);
            Assert.Single(xiaoyaEligible);
            Assert.Equal("小雅", xiaoyaEligible[0].Pack);
            Assert.Equal("开心", xiaoyaEligible[0].Name);

            Assert.Empty(catalog.EligibleForCharacter(stranger));

            // Strict whitelist check: Xiaoya cannot resolve Pry's sticker, Pry cannot resolve Xiaoya's
            Assert.Null(CharacterStickerPolicy.ResolveExplicitSticker("害羞", xiaoyaEligible));
            Assert.Equal("pry_shy", CharacterStickerPolicy.ResolveExplicitSticker("害羞", pryEligible));
            Assert.Null(CharacterStickerPolicy.ResolveExplicitSticker("开心", pryEligible));

            // Neutral reply does not spuriously emit fallback sticker
            Assert.Null(CharacterStickerPolicy.TrySelectFallbackSticker("「收到。」", "收到。", false, null, null, pryEligible));
            // Explicit emotional cue selects character's own matching sticker
            Assert.Equal("pry_shy", CharacterStickerPolicy.TrySelectFallbackSticker("普莱耳根一红，「才不是害羞呢！」", "才不是害羞呢！", false, null, null, pryEligible));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Sticker_packs_crud_and_character_auto_sticker_and_sse_survival_across_reconfigure()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pry-sticker-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        var nextResponseKind = "explicit_pry_shy";
        var fakeBuilder = WebApplication.CreateBuilder();
        fakeBuilder.Logging.ClearProviders();
        fakeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        var fakeProvider = fakeBuilder.Build();
        fakeProvider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            var seqs = new List<long>();
            foreach (Match m in Regex.Matches(body, @"\[seq=(\d+)\]"))
                if (long.TryParse(m.Groups[1].Value, out var seq) && !seqs.Contains(seq)) seqs.Add(seq);

            object payload = nextResponseKind switch
            {
                "explicit_pry_shy" => new
                {
                    version = 2,
                    mode = "immediate",
                    perceivedSeqs = seqs,
                    prose = "普莱偏过头小声嘀咕：「哼，才不是害羞呢！」",
                    sticker = "害羞",
                    cognitions = Array.Empty<object>(),
                    changes = Array.Empty<object>(),
                    intentions = Array.Empty<object>()
                },
                "other_char_steal_pry_sticker" => new
                {
                    version = 2,
                    mode = "immediate",
                    perceivedSeqs = seqs,
                    prose = "小雅笑了笑：「你好呀。」",
                    sticker = "害羞",
                    cognitions = Array.Empty<object>(),
                    changes = Array.Empty<object>(),
                    intentions = Array.Empty<object>()
                },
                _ => new
                {
                    version = 2,
                    mode = "immediate",
                    perceivedSeqs = seqs,
                    prose = "普莱点了点头：「收到啦。」",
                    cognitions = Array.Empty<object>(),
                    changes = Array.Empty<object>(),
                    intentions = Array.Empty<object>()
                }
            };
            var output = JsonSerializer.Serialize(payload);
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });

        await fakeProvider.StartAsync(Token);
        var endpoint = fakeProvider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        try
        {
            await JsonConfiguration.SaveAsync(Path.Combine(root, "preferences.json"), new UserPreferences
            {
                ActiveModelId = "chat-e2e",
                CustomModels =
                [
                    new ModelProfile
                    {
                        Id = "chat-e2e",
                        DisplayName = "Chat E2E",
                        ModelName = "chat-e2e",
                        Provider = "openai-compatible",
                        BaseUrl = endpoint + "/v1",
                        ContextSize = 16384,
                        MaxOutputTokens = 512,
                        Capabilities = new ModelCapabilities(Text: true, Vision: false)
                    }
                ],
                TurnTakingOverride = new TurnTakingSettings
                {
                    SplitReplies = true
                }
            }, Token);

            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = root;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(root, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Logging.ClearProviders();
            }, token: Token);
            await app.StartAsync(Token);
            using var http = app.CreateBackendHttpClient();
            var client = new Pry.Client.PryBackendClient(http);

            // 1. Default built-in pack is named 「普莱」 with 54 stickers
            var initialPacks = await client.GetStickerPacksAsync(Token);
            Assert.Contains(initialPacks.BuiltInPacks, p => p.Name == "普莱" && p.Count == 54);
            Assert.Contains(initialPacks.UserPacks, p => p.Name == "我的表情" && p.Editable);

            // 2. Create, import into, rename, move, and delete custom user packs
            var afterCreate = await client.CreateStickerPackAsync("猫猫日常", Token);
            Assert.Contains(afterCreate.UserPacks, p => p.Name == "猫猫日常");

            await using var pngStream = new MemoryStream(OnePixelPng);
            var uploaded = await client.UploadAsync(pngStream, "cat.png", "image/png", Token);
            var imported = await client.ImportStickerAsync(uploaded.Id, "小猫", ["可爱"], Token, pack: "猫猫日常");
            Assert.Equal("猫猫日常", imported.Pack);

            var afterRename = await client.RenameStickerPackAsync("猫猫日常", "萌宠", Token);
            Assert.DoesNotContain(afterRename.UserPacks, p => p.Name == "猫猫日常");
            Assert.Contains(afterRename.UserPacks, p => p.Name == "萌宠" && p.Count == 1);

            var afterMove = await client.UpdateStickerAsync(imported.Id,
                new UpdateStickerRequest("小猫", ["可爱"], "reaction", true) { Pack = "我的表情" }, Token);
            Assert.Equal("我的表情", afterMove.Pack);

            var afterDelete = await client.DeleteStickerPackAsync("萌宠", Token);
            Assert.DoesNotContain(afterDelete.UserPacks, p => p.Name == "萌宠");

            // 3. Live SSE stream MUST survive ReconfigureAsync (e.g. saving preferences / moving DesktopPet)!
            var room = await client.CreateConversationAsync("author-character", Token);
            using var sseCts = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var receivedAssistantMessages = new System.Collections.Concurrent.ConcurrentBag<string>();
            var streamConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var ev in client.ReadEventsAsync(room.Id, after: 0, sseCts.Token))
                    {
                        if (ev.Type == "session.ready" || ev.Type == "message.created")
                            streamConnected.TrySetResult();
                        if (ev.Type == "message.created" && ev.Data is JsonElement data &&
                            data.TryGetProperty("role", out var role) &&
                            string.Equals(role.GetString(), "Assistant", StringComparison.OrdinalIgnoreCase))
                        {
                            var sticker = data.TryGetProperty("stickerId", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "";
                            var text = data.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : "";
                            receivedAssistantMessages.Add($"{text}|{sticker}");
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }, Token);

            // Trigger an initial turn so SSE stream connects and starts receiving events
            nextResponseKind = "neutral";
            await client.SubmitTurnAsync(room.Id, new SubmitTurnRequest("你好", Immediate: true), Token);
            var waitFirst = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTimeOffset.UtcNow < waitFirst && receivedAssistantMessages.IsEmpty)
                await Task.Delay(50, Token);
            Assert.NotEmpty(receivedAssistantMessages);

            // Now trigger ReconfigureAsync via UpdatePreferencesAsync (exact same path as moving DesktopPet or changing theme!)
            var prefs = await client.GetPreferencesAsync(Token);
            await client.UpdatePreferencesAsync(new UpdateClientPreferencesRequest(
                null, null, null, prefs.DesktopPet with { Enabled = !prefs.DesktopPet.Enabled }, null, null, null, null), Token);

            // Send second turn on the SAME live SSE connection -> Pry sends text + explicit Pry sticker ("pry_shy")!
            nextResponseKind = "explicit_pry_shy";
            var beforeCount = receivedAssistantMessages.Count;
            await client.SubmitTurnAsync(room.Id, new SubmitTurnRequest("夸夸你", Immediate: true), Token);

            var waitSecond = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTimeOffset.UtcNow < waitSecond && receivedAssistantMessages.Count < beforeCount + 2)
                await Task.Delay(50, Token);

            // Both the text bubble AND standalone sticker bubble MUST arrive via the ORIGINAL live SSE stream!
            Assert.True(receivedAssistantMessages.Count >= beforeCount + 2,
                $"Live SSE missed messages after ReconfigureAsync! Received: {string.Join(", ", receivedAssistantMessages)}");
            Assert.Contains(receivedAssistantMessages, x => x.Contains("pry_shy", StringComparison.Ordinal));

            var history = await client.GetMessagesAsync(room.Id, 20, Token);
            Assert.Contains(history, m => m.Role == ChatRole.Assistant && m.StickerId == "pry_shy");

            sseCts.Cancel();
            await streamTask;

            // 4. Another character ("小雅", no built-in pack yet) MUST NOT be allowed to use "普莱"'s sticker!
            var otherChar = await client.CreateCharacterAsync(new SaveCharacterRequest(
                "小雅", "小雅测试卡", "你", "测试角色", "温柔", "轻声细语", [], [], new RuntimeState(),
                "你好。", CharacterPromptMode.Structured, "", null, false, null), Token);
            var otherRoom = await client.CreateConversationAsync(otherChar.Id, Token);
            nextResponseKind = "other_char_steal_pry_sticker";
            await client.SubmitTurnAsync(otherRoom.Id, new SubmitTurnRequest("打个招呼", Immediate: true), Token);

            var waitOther = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            IReadOnlyList<ChatMessage> otherHistory = [];
            while (DateTimeOffset.UtcNow < waitOther)
            {
                otherHistory = await client.GetMessagesAsync(otherRoom.Id, 20, Token);
                if (otherHistory.Any(m => m.Role == ChatRole.Assistant)) break;
                await Task.Delay(50, Token);
            }
            var otherReply = Assert.Single(otherHistory, m => m.Role == ChatRole.Assistant);
            Assert.Null(otherReply.StickerId);

            await app.StopAsync(Token);
        }
        finally
        {
            await fakeProvider.StopAsync(Token);
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(root, "memory.db"), root);
        }
    }

    [Fact]
    public async Task Gif_stickers_expose_animated_flag_motion_description_and_vision_storyboard_analysis()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pry-gif-motion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var capturedPrompts = new List<string>();

        var fakeBuilder = WebApplication.CreateBuilder();
        fakeBuilder.Logging.ClearProviders();
        fakeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        var fakeProvider = fakeBuilder.Build();
        fakeProvider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            capturedPrompts.Add(body);

            string output;
            using var reqDoc = JsonDocument.Parse(body);
            var decodedText = string.Join("\n", reqDoc.RootElement.GetProperty("messages").EnumerateArray()
                .Select(m => m.GetProperty("content").ValueKind == JsonValueKind.String
                    ? m.GetProperty("content").GetString() ?? ""
                    : m.GetProperty("content").GetRawText()));
            if (decodedText.Contains("动图表情分析助手", StringComparison.Ordinal))
            {
                output = JsonSerializer.Serialize(new
                {
                    name = "探头冒泡",
                    motionDescription = "小猫从角落突然探出头来挥手冒泡打招呼的连续动图",
                    emotions = new[] { "打招呼", "冒泡", "探头", "俏皮" }
                });
            }
            else
            {
                var seqs = new List<long>();
                foreach (Match m in Regex.Matches(body, @"\[seq=(\d+)\]"))
                    if (long.TryParse(m.Groups[1].Value, out var seq) && !seqs.Contains(seq)) seqs.Add(seq);
                output = JsonSerializer.Serialize(new
                {
                    version = 2,
                    mode = "immediate",
                    perceivedSeqs = seqs,
                    prose = "普莱挥挥手：「突然冒泡吓到你了吗？」",
                    cognitions = Array.Empty<object>(),
                    changes = Array.Empty<object>(),
                    intentions = Array.Empty<object>()
                });
            }
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = output } } } });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });

        await fakeProvider.StartAsync(Token);
        var endpoint = fakeProvider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        try
        {
            await JsonConfiguration.SaveAsync(Path.Combine(root, "preferences.json"), new UserPreferences
            {
                ActiveModelId = "vision-gif-model",
                CustomModels =
                [
                    new ModelProfile
                    {
                        Id = "vision-gif-model",
                        DisplayName = "Vision GIF Model",
                        ModelName = "vision-gif-model",
                        Provider = "openai-compatible",
                        BaseUrl = endpoint + "/v1",
                        ContextSize = 16384,
                        MaxOutputTokens = 512,
                        Capabilities = new ModelCapabilities(Text: true, Vision: true)
                    }
                ],
                TurnTakingOverride = new TurnTakingSettings { SplitReplies = false }
            }, Token);

            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = root;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(root, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Logging.ClearProviders();
            }, token: Token);
            await app.StartAsync(Token);
            using var http = app.CreateBackendHttpClient();
            var client = new Pry.Client.PryBackendClient(http);

            // 1. All 11 built-in Pry GIF stickers report IsAnimated=true and non-empty MotionDescription
            var allStickers = await client.GetStickersAsync(Token);
            var animatedBuiltIns = allStickers.Where(s => s.Source == StickerSource.BuiltIn && s.IsAnimated).ToArray();
            Assert.Equal(11, animatedBuiltIns.Length);
            Assert.All(animatedBuiltIns, s => Assert.False(string.IsNullOrWhiteSpace(s.MotionDescription)));

            // 2. Describe-motion endpoint analyzes storyboard via vision model and returns motion description
            await using var storyboardStream = new MemoryStream(OnePixelPng);
            var storyboardMedia = await client.UploadAsync(storyboardStream, "gif-storyboard.png", "image/png", Token);
            var described = await client.DescribeStickerMotionAsync(storyboardMedia.Id, "pry_appear.gif", Token);
            Assert.Equal("探头冒泡", described.SuggestedName);
            Assert.Contains("探出头", described.MotionDescription, StringComparison.Ordinal);
            Assert.Contains("打招呼", described.Emotions);

            // 3. Importing a GIF sticker with motionDescription persists & updates cleanly
            var realGifPath = Path.Combine(AppContext.BaseDirectory, "Resources", "Stickers", "pry_appear.gif");
            await using var gifStream = File.OpenRead(realGifPath);
            var gifMedia = await client.UploadAsync(gifStream, "my_appear.gif", "image/gif", Token);
            var imported = await client.ImportStickerAsync(gifMedia.Id, described.SuggestedName, described.Emotions, Token,
                pack: "我的表情", motionDescription: described.MotionDescription);
            Assert.True(imported.IsAnimated);
            Assert.Equal(described.MotionDescription, imported.MotionDescription);

            // 4. Sending the animated GIF sticker passes [动图表情：...；动态画面：...] text-only to the model (ZERO image bytes)
            capturedPrompts.Clear();
            var room = await client.CreateConversationAsync("author-character", Token);
            await client.SubmitTurnAsync(room.Id, new SubmitTurnRequest("", StickerId: imported.Id, Immediate: true), Token);

            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTimeOffset.UtcNow < deadline && capturedPrompts.Count == 0)
                await Task.Delay(50, Token);

            var promptJson = Assert.Single(capturedPrompts);
            using var sentDoc = JsonDocument.Parse(promptJson);
            var combined = string.Join("\n", sentDoc.RootElement.GetProperty("messages").EnumerateArray()
                .Select(m => m.GetProperty("content").ValueKind == JsonValueKind.String
                    ? m.GetProperty("content").GetString() ?? ""
                    : m.GetProperty("content").GetRawText()));

            Assert.Contains("[动图表情：探头冒泡；动态画面：小猫从角落突然探出头来挥手冒泡打招呼的连续动图", combined, StringComparison.Ordinal);
            Assert.DoesNotContain("image_url", promptJson, StringComparison.OrdinalIgnoreCase);

            await app.StopAsync(Token);
        }
        finally
        {
            await fakeProvider.StopAsync(Token);
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(root, "memory.db"), root);
        }
    }
}
