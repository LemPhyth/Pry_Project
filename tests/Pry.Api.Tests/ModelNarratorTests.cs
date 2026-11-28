using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Pry.Api.Narrative;
using Pry.Core.Abstractions;
using Pry.Core.Inference;
using Pry.Core.Models;
using Pry.Core.Narrative;
using Pry.Core.Prompting;
using Xunit;

namespace Pry.Api.Tests;

public sealed class ModelNarratorTests
{
    private const string Immediate = """
        {"prose":"她看完消息，说：「收到。」","mode":"immediate","perceivedSeqs":[7]}
        """;
    private const string CurrentInput = "[seq=7] 用户：审计当前输入，蓝色画笔。";

    [Fact]
    public async Task Compiled_current_event_reaches_one_real_model_port_with_bounded_options_and_host_identity()
    {
        var model = new RecordingModel(Immediate) { OutputCap = 96 };
        var call = CreateCall();
        var result = await new ModelNarrator(model).ProposeAsync(call, TestContext.Current.CancellationToken);

        Assert.Equal(NarratorOutcomeKind.DraftProduced, result.Kind);
        Assert.Equal(1, model.Calls);
        Assert.Equal(1, call.Budget.CallCount);
        Assert.DoesNotContain(CurrentInput, model.Prompt, StringComparison.Ordinal);
        Assert.Contains(ModelNarrator.OutputRules, model.Prompt, StringComparison.Ordinal);
        Assert.Equal(string.Concat(call.Assembly.Segments.Where(segment => segment.IsPresent)
            .Select(segment => segment.EmittedText)), model.Prompt);
        var input = Assert.Single(model.Messages!);
        Assert.Equal(ChatRole.User, input.Role);
        Assert.Equal(CurrentInput, input.Content);
        Assert.Equal(call.Request.ConversationId, input.ConversationId);
        Assert.Equal(call.Assembly.CurrentEventText, input.Content);
        Assert.Null(model.ImagePaths);
        Assert.NotNull(model.Options);
        Assert.False(model.Options.StructuredReplyPlan);
        Assert.True(model.Options.StructuredNarrative);
        Assert.False(model.Options.EnableThinking);
        Assert.Equal(96, model.Options.MaxOutputTokens);
        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        Assert.Equal(call.Request.InstanceId, draft.InstanceId);
        Assert.Equal(call.Request.ConversationId, draft.ConversationId);
        Assert.Equal(call.Request.BatchId, draft.BatchId);
        Assert.Equal(call.Request.StoryVersion, draft.StoryVersionBase);
        Assert.Equal(call.Request.OwnershipEpoch, draft.OwnershipEpoch);
        Assert.Equal(call.Request.DeletionEpoch, draft.DeletionEpoch);
        Assert.Equal(call.Request.ProcessedThroughAtIssue.Seq, draft.ReceivedThroughSeqAtIssue);
        Assert.Equal(7, draft.ProcessedThrough.Seq);
        Assert.Same(call.Request.Inputs[0], Assert.Single(draft.PerceivedInputRefs.Refs));
        var action = Assert.Single(draft.Actions);
        Assert.Equal(CommunicationMode.Immediate, action.Mode);
        Assert.Equal("收到。", action.ProseQuote);
        Assert.Equal(call.Request.ConversationId, action.TargetConversationId);
        Assert.Equal(1, action.PlannedSegmentCount);
        Assert.Empty(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request));
    }

    [Fact]
    public async Task Output_reservation_caps_the_request_even_when_model_allows_more()
    {
        var model = new RecordingModel(Immediate) { OutputCap = 4096 };
        var call = CreateCall();
        await new ModelNarrator(model).ProposeAsync(call, TestContext.Current.CancellationToken);
        Assert.Equal(call.Assembly.OutputReservationTokens, model.Options!.MaxOutputTokens);
    }

    [Fact]
    public async Task Explicit_silence_keeps_the_host_processed_watermark_without_inventing_attention_or_reply()
    {
        var model = new RecordingModel("""{"prose":"她继续看书，没有发言。","mode":"silence","perceivedSeqs":[]}""");
        var call = CreateCall();
        var result = await new ModelNarrator(model).ProposeAsync(call, TestContext.Current.CancellationToken);
        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        Assert.Equal(NarratorOutcomeKind.DraftProduced, result.Kind);
        Assert.Equal(7, draft.ProcessedThrough.Seq);
        Assert.Empty(draft.PerceivedInputRefs.Refs);
        var action = Assert.Single(draft.Actions);
        Assert.Equal(CommunicationMode.Silence, action.Mode);
        Assert.Null(action.ProseQuote);
        Assert.Equal(0, action.PlannedSegmentCount);
        Assert.Empty(draft.Intents);
        Assert.Empty(draft.KnowledgeCandidates);
        Assert.Empty(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request));
    }

    [Theory]
    [InlineData("immediate")]
    [InlineData("silence")]
    public async Task New_event_after_historical_silence_reaches_the_port_without_programmatic_speech_or_silence_override(string mode)
    {
        const string previousScene = "上一轮角色叙事：她因为用户当时想安静而合上画具袋，坐在窗边。";
        const string currentEvent = "[seq=7] 我看完啦，回来和你聊两句。你刚才在做什么？";
        var raw = JsonSerializer.Serialize(new { prose = mode == "immediate" ? "她抬头说：「刚把画具收好了。」" : "她抬头望过来，暂时没有开口。",
            mode, perceivedSeqs = new[] { 7 } });
        var model = new RecordingModel(raw);
        var call = CreateCall(currentEvent, previousScene);

        var result = await new ModelNarrator(model).ProposeAsync(call, TestContext.Current.CancellationToken);

        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        Assert.Equal(NarratorOutcomeKind.DraftProduced, result.Kind);
        Assert.Equal(1, model.Calls);
        Assert.Contains(previousScene, model.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(currentEvent, model.Prompt, StringComparison.Ordinal);
        var incoming = Assert.Single(model.Messages!);
        Assert.Equal(ChatRole.User, incoming.Role);
        Assert.Equal(currentEvent, incoming.Content);
        var action = Assert.Single(draft.Actions);
        Assert.Equal(mode == "immediate" ? CommunicationMode.Immediate : CommunicationMode.Silence, action.Mode);
        Assert.Empty(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request));
    }

    [Theory]
    [InlineData("immediate")]
    [InlineData("silence")]
    public async Task Due_event_without_new_input_uses_the_same_port_and_never_invents_input_attention_or_consumption(string mode)
    {
        const string dueEvent = "宿主到期事件：此前用户显式登记稍后续聊；真实来源为已处理输入。现在到期，宿主已许可本轮联系。没有新用户输入。";
        var raw = JsonSerializer.Serialize(new { prose = mode == "immediate" ? "她收好画具，说：「现在空下来啦。」" : "她仍在收拾画具，暂时不说话。",
            mode, perceivedSeqs = Array.Empty<long>() });
        var model = new RecordingModel(raw);
        var call = CreateCall(dueEvent, "她正在收拾画具。", NarrativeTriggerKind.IntentDue, requiresInput: false);

        var result = await new ModelNarrator(model).ProposeAsync(call, TestContext.Current.CancellationToken);

        Assert.Equal(NarratorOutcomeKind.DraftProduced, result.Kind);
        Assert.Equal(1, model.Calls);
        Assert.Equal(dueEvent, Assert.Single(model.Messages!).Content);
        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        Assert.Empty(draft.PerceivedInputRefs.Refs);
        Assert.Equal(call.Request.ProcessedThroughAtIssue, draft.ProcessedThrough);
        Assert.Equal(call.Request.ConversationId, Assert.Single(draft.Actions).TargetConversationId);
        Assert.Empty(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request));
    }

    [Fact]
    public async Task Due_event_cannot_claim_attention_to_a_historical_message_as_new_input()
    {
        var model = new RecordingModel("""{"prose":"她抬头看窗外。","mode":"silence","perceivedSeqs":[7]}""");
        var call = CreateCall("宿主到期事件；无新用户输入。", trigger: NarrativeTriggerKind.IntentDue, requiresInput: false);
        var result = await new ModelNarrator(model).ProposeAsync(call, TestContext.Current.CancellationToken);
        Assert.Equal(NarratorOutcomeKind.MalformedResponse, result.Kind);
        Assert.Null(result.Draft);
        Assert.Equal(1, model.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("普通正文不能冒充结构化主叙事")]
    [InlineData("```json\n{}\n```")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"prose":"她看书","mode":"deferred","perceivedSeqs":[]}""")]
    [InlineData("""{"prose":"她说：「不能暗中发送」","mode":"silence","perceivedSeqs":[]}""")]
    [InlineData("""{"prose":"她说：「 」","mode":"immediate","perceivedSeqs":[]}""")]
    [InlineData("""{"prose":"她看书","mode":"immediate","perceivedSeqs":[]}""")]
    [InlineData("""{"prose":"她说：」错「","mode":"immediate","perceivedSeqs":[]}""")]
    [InlineData("""{"prose":"她看书","mode":"silence","perceivedSeqs":[8]}""")]
    [InlineData("""{"prose":"她看书","prose":"覆盖","mode":"silence","perceivedSeqs":[]}""")]
    public async Task Bad_or_unsupported_model_responses_are_errors_and_never_silence(string raw)
    {
        var model = new RecordingModel(raw);
        var result = await new ModelNarrator(model).ProposeAsync(CreateCall(), TestContext.Current.CancellationToken);
        Assert.Equal(NarratorOutcomeKind.MalformedResponse, result.Kind);
        Assert.Null(result.Draft);
        Assert.False(result.IsUsable);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task Resilient_parser_ignores_forged_extra_fields_and_accepts_wrapped_json_and_narration_repetition()
    {
        var call = CreateCall();
        var raw = """
            <think>先想一下</think>```json
            {"prose":"收到。她又说：「收到。」","mode":"immediate","perceivedSeqs":["7",7],"instanceId":"forged","reply":"被篡改的回复"}
            ```
            """;
        var model = new RecordingModel(raw);
        var result = await new ModelNarrator(model).ProposeAsync(call, TestContext.Current.CancellationToken);
        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        Assert.Equal(call.Request.InstanceId, draft.InstanceId);
        Assert.Equal("收到。", Assert.Single(draft.Actions).ProseQuote);
        Assert.Single(draft.PerceivedInputRefs.Refs);
        Assert.Empty(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request));
    }

    [Theory]
    [InlineData("她微笑着点点头：『今天过得怎么样？』", "今天过得怎么样？")]
    [InlineData("她微笑着点点头：“今天过得怎么样？”", "今天过得怎么样？")]
    [InlineData("她微笑着点点头：\"今天过得怎么样？\"", "今天过得怎么样？")]
    [InlineData("她微笑着点点头：‘今天过得怎么样？’", "今天过得怎么样？")]
    [InlineData("她轻声回应：今天辛苦啦，早点休息。", "今天辛苦啦，早点休息。")]
    [InlineData("我理解你的感受，工作确实会让人疲惫，先歇一会儿吧。", "我理解你的感受，工作确实会让人疲惫，先歇一会儿吧。")]
    public async Task Resilient_speech_boundary_binds_standard_quotes_and_colon_speech_verbatim(
        string prose, string expectedReply)
    {
        var raw = JsonSerializer.Serialize(new { prose, mode = "immediate", perceivedSeqs = new[] { 7 } });
        var call = CreateCall();
        var result = await new ModelNarrator(new RecordingModel(raw)).ProposeAsync(call, TestContext.Current.CancellationToken);
        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        Assert.Equal(expectedReply, Assert.Single(draft.Actions).ProseQuote);
        Assert.Empty(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request));
    }

    [Theory]
    [InlineData("她心想：今天好安静。")]
    [InlineData("她轻轻放下茶杯，安静地看着窗外。")]
    [InlineData("（轻轻叹了口气，没有说话）")]
    [InlineData("我轻轻放下手中的笔，目光落在窗外。")]
    public async Task Stage_directions_and_internal_thoughts_without_speech_remain_rejected(string prose)
    {
        var raw = JsonSerializer.Serialize(new { prose, mode = "immediate", perceivedSeqs = new[] { 7 } });
        var result = await new ModelNarrator(new RecordingModel(raw)).ProposeAsync(CreateCall(), TestContext.Current.CancellationToken);
        Assert.Equal(NarratorOutcomeKind.MalformedResponse, result.Kind);
        Assert.Null(result.Draft);
    }

    [Fact]
    public void Compact_local_models_use_mode_first_v1_by_default_while_cloud_and_larger_local_models_use_v2()
    {
        var defaultConfig = new ConfigurationBuilder().Build();
        var defaultOptions = new ReplyEngineOptions(defaultConfig);
        var explicitConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Pry:NarrativeProposalVersion"] = "2" })
            .Build();
        var explicitOptions = new ReplyEngineOptions(explicitConfig);

        var local17b = new ModelProfile { Id = "qwen3-1.7b-local", DisplayName = "Qwen3 1.7B", Provider = "local-llama", ModelName = "qwen3-1.7b" };
        var local9b = new ModelProfile { Id = "qwen3.5-9b-local", DisplayName = "Qwen3.5 9B", Provider = "local-llama", ModelName = "qwen3.5-9b" };
        var remoteSmall = new ModelProfile { Id = "remote-3b", DisplayName = "Remote 3B", Provider = "openai-compatible", ModelName = "qwen-3b" };

        Assert.Equal(1, NarrativeHost.ResolveProposalVersion(defaultOptions, local17b, due: null));
        Assert.Equal(2, NarrativeHost.ResolveProposalVersion(defaultOptions, local9b, due: null));
        Assert.Equal(2, NarrativeHost.ResolveProposalVersion(defaultOptions, remoteSmall, due: null));
        Assert.Equal(2, NarrativeHost.ResolveProposalVersion(explicitOptions, local17b, due: null));
    }

    [Fact]
    public async Task Chronological_history_moves_budgeted_recent_messages_into_multi_turn_chat_messages()
    {
        var request = new NarrativeRequest
        {
            InstanceId = CharacterInstanceId.Create("instance-mt"), ConversationId = "room-mt",
            BatchId = "batch-mt", Inputs = [new InputRef(3, "3", "room-mt")],
            Trigger = NarrativeTriggerKind.UserInput, RequiresInput = true, StoryVersion = 1, DeletionEpoch = 1,
            OwnershipEpoch = 1, IssuedByWriter = "host", ProcessedThroughAtIssue = new ProcessedThroughSeq(2),
            IssuedAtUtc = DateTimeOffset.UtcNow,
        };
        var history = new[]
        {
            new ChatMessage(1, "room-mt", ChatRole.User, "我每天早上喝美式咖啡", DateTimeOffset.UtcNow.AddMinutes(-2)),
            new ChatMessage(2, "room-mt", ChatRole.Assistant, "记下来啦，每天早上美式！", DateTimeOffset.UtcNow.AddMinutes(-1)),
        };
        var assembly = new NarrativeContextCompiler().Compile(request, new NarrativeContextPayloads
        {
            Identity = "测试角色", OutputRules = ModelNarrator.OutputRules,
            CurrentEvent = new NarrativeContextUnit("input:3", "room-mt", "[seq=3] 我早上喝什么？"),
            RecentMessages = history.Reverse().Select(m => new NarrativeContextUnit("message:" + m.Id, "room-mt", m.Role + ": " + m.Content)).ToArray(),
            Budget = new ContextBudget(ContextTokens: 4096, OutputTokens: 512),
        });
        Assert.True(assembly.Accepted);
        var budget = new NarratorCallBudget(); budget.Consume();
        var call = new NarratorCall { Request = request, Assembly = assembly, Budget = budget };
        var model = new RecordingModel("""{"mode":"immediate","prose":"「美式咖啡呀！」","perceivedSeqs":[3]}""");

        var outcome = await new ModelNarrator(model, 1, history).ProposeAsync(call, TestContext.Current.CancellationToken);
        Assert.Equal(NarratorOutcomeKind.DraftProduced, outcome.Kind);
        Assert.DoesNotContain("我每天早上喝美式咖啡", model.Prompt, StringComparison.Ordinal);
        Assert.Equal(3, model.Messages!.Count);
        Assert.Equal(ChatRole.User, model.Messages[0].Role);
        Assert.Equal("我每天早上喝美式咖啡", model.Messages[0].Content);
        Assert.Equal(ChatRole.Assistant, model.Messages[1].Role);
        Assert.Equal("记下来啦，每天早上美式！", model.Messages[1].Content);
        Assert.Equal(ChatRole.User, model.Messages[2].Role);
        Assert.Contains("[seq=3]", model.Messages[2].Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("她说：「收到。」她又说：「收到。」", NarrativeContractReason.ActionBindingAmbiguous)]
    public async Task Existing_binder_rejects_truly_ambiguous_duplicate_speech_without_rewriting_a_reply(
        string prose, NarrativeContractReason expected)
    {
        var raw = JsonSerializer.Serialize(new { prose, mode = "immediate", perceivedSeqs = new[] { 7 } });
        var model = new RecordingModel(raw);
        var call = CreateCall();
        var result = await new ModelNarrator(model).ProposeAsync(call, TestContext.Current.CancellationToken);
        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        var rejection = Assert.Single(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request));
        Assert.Equal(expected, rejection.Reason);
        Assert.Equal("收到。", Assert.Single(draft.Actions).ProseQuote);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task Oversized_stream_stops_before_the_remaining_chunks_and_keeps_only_bounded_raw_text()
    {
        var model = new RecordingModel("unused") { Chunks = ["{", new string('a', ModelNarrator.MaximumRawPayloadCharacters), "never-read"] };
        var result = await new ModelNarrator(model).ProposeAsync(CreateCall(), TestContext.Current.CancellationToken);
        Assert.Equal(NarratorOutcomeKind.MalformedResponse, result.Kind);
        Assert.Equal("narrator_payload_too_large", result.Detail);
        Assert.Equal("{", result.RawPayload);
        Assert.Equal(2, model.ChunksRead);
    }

    [Fact]
    public async Task Provider_failure_and_timeout_have_distinct_outcomes_and_do_not_echo_diagnostics()
    {
        var failed = new RecordingModel("") { Failure = new ModelProviderException(ProviderErrorCodes.Auth,
            "diagnostic-private-value", false, diagnosticDetails: "diagnostic-private-value") };
        var failure = await new ModelNarrator(failed).ProposeAsync(CreateCall(), TestContext.Current.CancellationToken);
        Assert.Equal(NarratorOutcomeKind.ProviderFailed, failure.Kind);
        Assert.DoesNotContain("diagnostic-private-value", failure.Detail!, StringComparison.Ordinal);
        Assert.Null(failure.Draft);

        var slow = new RecordingModel("") { Failure = new ModelProviderException(ProviderErrorCodes.Timeout, "timeout", true) };
        var timeout = await new ModelNarrator(slow).ProposeAsync(CreateCall(), TestContext.Current.CancellationToken);
        Assert.Equal(NarratorOutcomeKind.TimedOut, timeout.Kind);
        Assert.Null(timeout.Draft);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_even_after_partial_json()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var model = new RecordingModel(Immediate) { AfterFirstChunk = source.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ModelNarrator(model).ProposeAsync(CreateCall(), source.Token));
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task A_reserved_call_cannot_be_replayed_through_another_adapter()
    {
        var first = new RecordingModel(Immediate);
        var second = new RecordingModel(Immediate);
        var call = CreateCall();
        await new ModelNarrator(first).ProposeAsync(call, TestContext.Current.CancellationToken);
        var rejection = await Assert.ThrowsAsync<NarrativeContextAssemblyRejectedException>(() =>
            new ModelNarrator(second).ProposeAsync(call, TestContext.Current.CancellationToken));
        Assert.Equal(NarrativeCompileReason.SecondCallNotPermitted, rejection.Reason);
        Assert.Equal(1, first.Calls);
        Assert.Equal(0, second.Calls);
    }

    [Fact]
    public async Task A_rejected_or_cross_scope_assembly_never_calls_the_model()
    {
        var model = new RecordingModel(Immediate);
        var call = CreateCall();
        var invalid = call with { Assembly = call.Assembly with { ConversationId = "another-conversation" } };
        var rejection = await Assert.ThrowsAsync<NarrativeContextAssemblyRejectedException>(() =>
            new ModelNarrator(model).ProposeAsync(invalid, TestContext.Current.CancellationToken));
        Assert.Equal(NarrativeCompileReason.CallScopeMismatch, rejection.Reason);
        Assert.Equal(0, model.Calls);
    }

    private static NarratorCall CreateCall(string currentEvent = CurrentInput, string? previousScene = null,
        NarrativeTriggerKind trigger = NarrativeTriggerKind.UserInput, bool requiresInput = true)
    {
        var request = new NarrativeRequest
        {
            InstanceId = CharacterInstanceId.Create("instance-narrator-tests"), ConversationId = "actual-conversation",
            BatchId = "actual-batch", Inputs = requiresInput ? [new InputRef(7, "actual-message-id", "actual-conversation")] : [],
            Trigger = trigger, RequiresInput = requiresInput, StoryVersion = 9, DeletionEpoch = 3, OwnershipEpoch = 5,
            IssuedByWriter = "actual-host", ProcessedThroughAtIssue = new ProcessedThroughSeq(6),
            IssuedAtUtc = DateTimeOffset.UtcNow,
        };
        var assembly = new NarrativeContextCompiler().Compile(request, new NarrativeContextPayloads
        {
            Identity = "合成角色：正在收拾画具。", OutputRules = ModelNarrator.OutputRules,
            CurrentEvent = new NarrativeContextUnit("event:current", request.ConversationId, currentEvent), State = previousScene ?? "",
            Budget = new ContextBudget(ContextTokens: 4096, OutputTokens: 512),
        });
        Assert.True(assembly.Accepted, assembly.Detail);
        var budget = new NarratorCallBudget();
        budget.Consume();
        return new NarratorCall { Request = request, Assembly = assembly, Budget = budget };
    }

    private sealed class RecordingModel(string response) : IChatModel
    {
        public int OutputCap { get; init; } = 512;
        public ModelProfile Profile => new() { Id = "test-model", DisplayName = "test-model", MaxOutputTokens = OutputCap };
        public string[]? Chunks { get; init; }
        public Exception? Failure { get; init; }
        public Action? AfterFirstChunk { get; init; }
        public int Calls { get; private set; }
        public int ChunksRead { get; private set; }
        public string Prompt { get; private set; } = "";
        public IReadOnlyList<ChatMessage>? Messages { get; private set; }
        public IReadOnlyList<string>? ImagePaths { get; private set; }
        public ChatRequestOptions? Options { get; private set; }

        public async IAsyncEnumerable<string> StreamAsync(string systemPrompt, IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<string>? imagePaths, ChatRequestOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            Prompt = systemPrompt;
            Messages = messages;
            ImagePaths = imagePaths;
            Options = options;
            await Task.Yield();
            if (Failure is not null) throw Failure;
            var chunks = Chunks ?? [response[..(response.Length / 2)], response[(response.Length / 2)..]];
            foreach (var chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ChunksRead++;
                yield return chunk;
                if (ChunksRead == 1) AfterFirstChunk?.Invoke();
            }
        }
    }
}
