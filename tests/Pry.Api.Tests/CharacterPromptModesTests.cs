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
using Pry.Api.Narrative;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Configuration;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Prompting;
using Xunit;

namespace Pry.Api.Tests;

public sealed class CharacterPromptModesTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Structured_and_legacy_prompt_modes_are_mutually_exclusive_and_render_upgraded_template()
    {
        var structured = new CharacterDefinition
        {
            Id = "pry-s",
            Name = "普莱",
            UserName = "笨蛋",
            Identity = "魔界成绩优异的猫娘公主",
            Relationship = "熟络的损友兼日常陪伴者",
            Personality = "傲娇冒失、嘴硬心软",
            HobbiesAndHabits = "爱打游戏、偶尔熬夜、爱吃甜食",
            SpeechStyle = "口语自然、带轻快反问",
            BehavioralRules = ["始终保持角色身份"],
            WorldFacts = ["来自魔界"],
            PromptMode = CharacterPromptMode.Structured,
            LegacySystemPrompt = "SHOULD_NOT_APPEAR_IN_STRUCTURED",
            LegacyPresetDialogues = [new CharacterPresetDialogue("U", "A")]
        };

        var structuredPrompt = new PromptBuilder().Build(new PromptContext(structured, new RuntimeState(), [], [], [], "", null), includeState: false);
        Assert.Contains("# 角色身份", structuredPrompt);
        Assert.Contains("你是普莱", structuredPrompt);
        Assert.Contains("熟络的损友兼日常陪伴者", structuredPrompt);
        Assert.Contains("爱打游戏、偶尔熬夜、爱吃甜食", structuredPrompt);
        Assert.Contains("# 行为边界", structuredPrompt);
        Assert.Contains("# 世界观与不可擅改的既定事实", structuredPrompt);
        Assert.DoesNotContain("SHOULD_NOT_APPEAR_IN_STRUCTURED", structuredPrompt);

        var legacy = structured with
        {
            PromptMode = CharacterPromptMode.Legacy,
            LegacySystemPrompt = "你是普莱，只使用完整系统提示词。"
        };
        var legacyPrompt = new PromptBuilder().Build(new PromptContext(legacy, new RuntimeState(), [], [], [], "", null), includeState: false);
        Assert.StartsWith("你是普莱，只使用完整系统提示词。", legacyPrompt);
        Assert.DoesNotContain("熟络的损友兼日常陪伴者", legacyPrompt);
        Assert.DoesNotContain("爱打游戏、偶尔熬夜、爱吃甜食", legacyPrompt);
    }

    [Fact]
    public async Task Legacy_mode_saves_and_injects_preset_user_and_assistant_messages_into_model_request()
    {
        var root = Path.Combine(Path.GetTempPath(), "pry-char-presets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var capturedPayloads = new List<string>();

        var fakeBuilder = WebApplication.CreateSlimBuilder();
        fakeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        fakeBuilder.Logging.ClearProviders();
        await using var fakeProvider = fakeBuilder.Build();
        fakeProvider.MapPost("/v1/chat/completions", async (HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync();
            capturedPayloads.Add(raw);

            using var doc = JsonDocument.Parse(raw);
            var lastContent = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() ?? "";
            var seqs = Regex.Matches(lastContent, @"\[seq=(\d+)\]").Select(m => int.Parse(m.Groups[1].Value)).Distinct().ToArray();
            if (seqs.Length == 0) seqs = [1];

            var narratorPayload = JsonSerializer.Serialize(new
            {
                version = 2,
                mode = "immediate",
                ackSeqs = seqs,
                perceivedSeqs = seqs,
                prose = "普莱眨眨眼哼道：「哼，才不是专门等你上线呢！」",
                cognitions = Array.Empty<object>(),
                changes = Array.Empty<object>(),
                intentions = Array.Empty<object>()
            });
            return Results.Json(new
            {
                id = "chatcmpl-preset-test",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = narratorPayload }, finish_reason = "stop" } }
            });
        });

        await fakeProvider.StartAsync(Token);
        var endpoint = fakeProvider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        try
        {
            await JsonConfiguration.SaveAsync(Path.Combine(root, "preferences.json"), new UserPreferences
            {
                ActiveModelId = "test-chat",
                CustomModels =
                [
                    new ModelProfile
                    {
                        Id = "test-chat",
                        DisplayName = "Test Chat",
                        ModelName = "test-chat",
                        Provider = "openai-compatible",
                        BaseUrl = endpoint + "/v1",
                        ContextSize = 16384,
                        MaxOutputTokens = 512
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
            var client = new PryBackendClient(http);

            // 1. Create a Full-Prompt (Legacy) character with preset User/Assistant dialogue pairs
            var created = await client.CreateCharacterAsync(new SaveCharacterRequest(
                Name: "普莱",
                CardName: "普莱-完整提示词",
                UserName: "你",
                Identity: "隐藏的结构化身份",
                Personality: "隐藏的结构化性格",
                SpeechStyle: "隐藏的结构化语气",
                BehavioralRules: [],
                WorldFacts: [],
                InitialState: new RuntimeState(),
                Greeting: "哼，你可算来了。",
                PromptMode: CharacterPromptMode.Legacy,
                LegacySystemPrompt: "你是魔界猫娘公主普莱，傲娇但爱打游戏。",
                AvatarMediaId: null,
                ClearAvatar: false,
                AvatarDisplay: new ImageDisplayPreferences())
            {
                Relationship = "损友",
                HobbiesAndHabits = "熬夜打游戏",
                LegacyPresetDialogues =
                [
                    new CharacterPresetDialogue("早安，昨晚又熬夜了吧？", "才、才没有！我那是在复盘魔界战术！")
                ]
            }, Token);

            Assert.Equal(CharacterPromptMode.Legacy, created.PromptMode);
            Assert.Equal("损友", created.Relationship);
            Assert.Equal("熬夜打游戏", created.HobbiesAndHabits);
            Assert.Single(created.LegacyPresetDialogues);
            Assert.Equal("早安，昨晚又熬夜了吧？", created.LegacyPresetDialogues[0].User);

            // Summary list exposes PromptMode directly for roster badges
            var roster = await client.GetCharactersAsync(Token);
            Assert.Equal(CharacterPromptMode.Legacy, roster.Single(x => x.Id == created.Id).PromptMode);

            // 2. Submit a real chat turn and verify the model receives:
            //    [0] system (LegacySystemPrompt, NO structured fields),
            //    [1] user (preset User dialogue),
            //    [2] assistant (preset Assistant dialogue formatted as valid Narrator v2 JSON),
            //    [3] user (actual current turn)
            var db = app.Services.GetRequiredService<MemoryDatabase>();
            await db.EnsureConversationAsync("room-preset-dialogue", created.Id, Token);

            using var submit = await http.PostAsJsonAsync("api/v1/conversations/room-preset-dialogue/turns",
                new SubmitTurnRequest("晚上一起开黑吗？", Immediate: true), Token);
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTimeOffset.UtcNow < deadline && capturedPayloads.Count == 0)
                await Task.Delay(40, Token);

            var rawPayload = Assert.Single(capturedPayloads);
            using var doc = JsonDocument.Parse(rawPayload);
            var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            Assert.Equal(4, messages.Length);

            Assert.Equal("system", messages[0].GetProperty("role").GetString());
            var sysText = messages[0].GetProperty("content").GetString() ?? "";
            Assert.Contains("你是魔界猫娘公主普莱", sysText);
            Assert.DoesNotContain("隐藏的结构化身份", sysText);

            Assert.Equal("user", messages[1].GetProperty("role").GetString());
            Assert.Contains("早安，昨晚又熬夜了吧？", messages[1].GetProperty("content").GetString());

            Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
            var presetAssistantJson = messages[2].GetProperty("content").GetString() ?? "";
            using var assistantDoc = JsonDocument.Parse(presetAssistantJson);
            Assert.Equal("immediate", assistantDoc.RootElement.GetProperty("mode").GetString());
            Assert.Contains("才、才没有！我那是在复盘魔界战术！", assistantDoc.RootElement.GetProperty("prose").GetString());

            Assert.Equal("user", messages[3].GetProperty("role").GetString());
            Assert.Contains("晚上一起开黑吗？", messages[3].GetProperty("content").GetString());

            await app.StopAsync(Token);
        }
        finally
        {
            await fakeProvider.StopAsync(Token);
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(root, "memory.db"), root);
        }
    }
}
