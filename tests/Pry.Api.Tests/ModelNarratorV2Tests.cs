using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pry.Api.Narrative;
using Pry.Core.Abstractions;
using Pry.Core.Models;
using Pry.Core.Narrative;
using Pry.Core.Prompting;
using Xunit;

namespace Pry.Api.Tests;

public sealed class ModelNarratorV2Tests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Issued = new(2026, 11, 17, 12, 0, 0, TimeSpan.FromHours(8));

    private static JsonObject Proposal(string mode = "silence") => new()
    {
        ["version"] = 2, ["prose"] = mode == "immediate" ? "她放下画笔说：「先把这幅画收好。」" : "她没有答应替用户出门，只想先把这幅画收好。",
        ["mode"] = mode, ["perceivedSeqs"] = new JsonArray(7),
        ["cognitions"] = new JsonArray(), ["changes"] = new JsonArray(), ["intentions"] = new JsonArray(),
    };
    private static JsonObject Intention(int after = 60, int ttl = 60) => new()
        { ["topic"] = "继续画画", ["afterSeconds"] = after, ["ttlSeconds"] = ttl };

    [Theory]
    [InlineData("immediate", CommunicationMode.Immediate)]
    [InlineData("silence", CommunicationMode.Silence)]
    [InlineData("deferred", CommunicationMode.Deferred)]
    public async Task V2_normalizes_candidates_and_intents_with_only_host_identity_and_time(string mode, CommunicationMode expected)
    {
        var node = Proposal(mode);
        var prose = node["prose"]!.GetValue<string>();
        node["cognitions"] = new JsonArray(new JsonObject { ["kind"] = "CharacterBelief", ["quote"] = prose });
        node["changes"] = new JsonArray(new JsonObject { ["domain"] = "motive", ["text"] = "先收好画作" });
        node["intentions"] = new JsonArray(Intention());
        var model = new RecordingModel(node.ToJsonString());
        var call = Call();
        var result = await new ModelNarrator(model, 2).ProposeAsync(call, Token);
        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        Assert.Equal(NarratorOutcomeKind.DraftProduced, result.Kind);
        Assert.Equal(call.Request.InstanceId, draft.InstanceId);
        Assert.Equal(call.Request.StoryVersion, draft.StoryVersionBase);
        Assert.Equal(call.Request.OwnershipEpoch, draft.OwnershipEpoch);
        Assert.Equal(call.Request.DeletionEpoch, draft.DeletionEpoch);
        Assert.Equal(Issued, draft.ProposedAtUtc);
        Assert.Same(call.Request.Inputs[0], Assert.Single(draft.PerceivedInputRefs.Refs));
        Assert.Equal(7, draft.ProcessedThrough.Seq);
        var cognition = Assert.Single(draft.KnowledgeCandidates);
        Assert.Equal(call.Request.InstanceId, cognition.InstanceId);
        Assert.Equal(CognitionOrigin.NarrativeProse, cognition.Origin);
        Assert.Equal(CognitionKind.CharacterBelief, cognition.Kind);
        Assert.Equal(.6, cognition.Confidence);
        Assert.Equal(prose, cognition.Claim);
        Assert.Equal("prose:" + draft.ProposalId, Assert.Single(cognition.EvidenceRefs));
        Assert.Equal(2, draft.Continuity!.ProposalVersion);
        Assert.Equal(new NarrativeStateChange("motive", "先收好画作"), Assert.Single(draft.Continuity.Changes));
        var intent = Assert.Single(draft.Intents);
        Assert.Equal("commit-" + draft.ProposalId, intent.SourceCommitId);
        Assert.Equal(call.Request.InstanceId, intent.InstanceId);
        Assert.Equal(NarrativeIntentStatus.Pending, intent.Status);
        Assert.Equal(Issued.ToUniversalTime().AddSeconds(60), intent.EarliestDueAtUtc);
        Assert.Equal(Issued.ToUniversalTime().AddSeconds(120), intent.LatestDueAtUtc);
        Assert.False(intent.ProactiveSendPermitted);
        var action = Assert.Single(draft.Actions);
        Assert.Equal(expected, action.Mode);
        Assert.Equal(call.Request.ConversationId, action.TargetConversationId);
        Assert.Equal(mode == "deferred" ? intent.IntentId : null, action.DeferredIntentId);
        Assert.Equal(mode == "immediate" ? 1 : 0, action.PlannedSegmentCount);
        Assert.Equal(mode == "immediate" ? "先把这幅画收好。" : null, action.ProseQuote);
        Assert.Empty(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request));
        Assert.Equal(1, model.Calls);
        Assert.Equal(2, model.Options!.NarrativeProposalVersion);
        Assert.True(model.Options.StructuredNarrative);
        Assert.False(model.Options.EnableThinking);
        Assert.Equal(call.Assembly.OutputReservationTokens, model.Options.MaxOutputTokens);
        Assert.Contains(ModelNarrator.RulesForVersion(2), model.Prompt, StringComparison.Ordinal);
        Assert.Equal(call.Assembly.CurrentEventText, Assert.Single(model.Messages!).Content);
    }

    [Theory]
    [InlineData("CharacterFiction")] [InlineData("CharacterBelief")] [InlineData("Proposal")]
    public async Task Cognition_quotes_preserve_negation_conditions_and_exact_characters(string kind)
    {
        const string quote = " 如果下雨，她并不打算出门 ";
        var node = Proposal(); node["prose"] = "她想：" + quote + "，准备收画。";
        node["cognitions"] = new JsonArray(new JsonObject { ["kind"] = kind, ["quote"] = quote });
        var result = await new ModelNarrator(new RecordingModel(node.ToJsonString()), 2).ProposeAsync(Call(), Token);
        var candidate = Assert.Single(result.Draft!.KnowledgeCandidates);
        Assert.Equal(quote, candidate.Claim);
        Assert.Equal(Enum.Parse<CognitionKind>(kind), candidate.Kind);
    }

    [Theory]
    [InlineData(NarrativeTriggerKind.IntentDue)] [InlineData(NarrativeTriggerKind.SceneAdvance)]
    public async Task Input_free_events_keep_watermark_and_can_commit_deferred_without_any_history(NarrativeTriggerKind trigger)
    {
        var node = Proposal("deferred"); node["perceivedSeqs"] = new JsonArray();
        node["intentions"] = new JsonArray(Intention());
        var model = new RecordingModel(node.ToJsonString());
        var call = Call(trigger: trigger, withInput: false);
        var runner = new NarrativeRoundRunner(new ModelNarrator(model, 2), "host");
        var result = await runner.RunAsync(call.Request, Payload(call.Request), TimeSpan.FromSeconds(5), Issued, Token);
        Assert.True(result.Accepted);
        Assert.Equal(NarrativeRoundDisposition.Deferred, result.Disposition);
        Assert.Empty(result.HistoryEntries);
        Assert.Equal(call.Request.ProcessedThroughAtIssue, result.Draft!.ProcessedThrough);
        Assert.Empty(result.Draft.PerceivedInputRefs.Refs);
        Assert.Null(Assert.Single(result.Draft.Actions).ProseQuote);
        var commit = NarrativeRoundRunner.BuildCommit(result.Draft, call.Request, Issued, "host");
        Assert.Equal(commit.CommitId, Assert.Single(commit.Intents).SourceCommitId);
        Assert.Empty(commit.ConsumedInputSeqs);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task Upper_bounds_are_accepted_and_motive_can_be_explicitly_finished()
    {
        var node = Proposal(); var quote = new string('画', 320); node["prose"] = quote + "。";
        node["cognitions"] = new JsonArray(Enumerable.Range(0, 6).Select(_ => (JsonNode)new JsonObject
            { ["kind"] = "CharacterFiction", ["quote"] = quote }).ToArray());
        node["changes"] = new JsonArray(new[] { "scene", "mood", "motive", "relationship" }.Select(domain => (JsonNode)new JsonObject
            { ["domain"] = domain, ["text"] = domain == "motive" ? "" : new string('画', 320) }).ToArray());
        node["intentions"] = new JsonArray(Enumerable.Range(0, 3).Select(_ =>
        { var item = Intention(604800, 86400); item["topic"] = new string('画', 160); return (JsonNode)item; }).ToArray());
        var result = await new ModelNarrator(new RecordingModel(node.ToJsonString()), 2).ProposeAsync(Call(), Token);
        Assert.Equal(NarratorOutcomeKind.DraftProduced, result.Kind);
        Assert.Equal(6, result.Draft!.KnowledgeCandidates.Count);
        Assert.Equal(4, result.Draft.Continuity!.Changes.Count);
        Assert.Equal("", result.Draft.Continuity.Changes.Single(x => x.Domain == "motive").Text);
        Assert.Equal(3, result.Draft.Intents.Count);
    }

    [Theory]
    [MemberData(nameof(InvalidProposals))]
    public async Task Invalid_v2_proposals_fail_without_silence_or_partial_effects(string scenario, string raw)
    {
        var model = new RecordingModel(raw);
        var result = await new ModelNarrator(model, 2).ProposeAsync(Call(), Token);
        Assert.Equal(NarratorOutcomeKind.MalformedResponse, result.Kind);
        Assert.False(result.IsUsable, scenario); Assert.Null(result.Draft);
        Assert.Equal(1, model.Calls);
    }

    public static IEnumerable<object[]> InvalidProposals()
    {
        static object[] Change(string label, string field, string raw) { var node = Proposal(); node[field] = JsonNode.Parse(raw); return [label, node.ToJsonString()]; }
        foreach (var value in new[] { "1", "3", "\"2\"", "null", "{}", "2.5" }) yield return Change("version " + value, "version", value);
        foreach (var field in new[] { "version", "prose", "mode", "perceivedSeqs", "cognitions", "changes", "intentions" })
        { var node = Proposal(); node.Remove(field); yield return ["missing " + field, node.ToJsonString()]; }
        foreach (var field in new[] { "instanceId", "recipient", "storyVersion", "deletionEpoch", "reply", "permission" })
            yield return Change("forged " + field, field, "\"forged\"");
        foreach (var field in new[] { "cognitions", "changes", "intentions" })
            foreach (var value in new[] { "null", "{}", "\"array\"" }) yield return Change(field + " " + value, field, value);
        foreach (var kind in new[] { "UserReportedFact", "ConfirmedAgreement", "NarrativeProse", "characterfiction", "0" })
            yield return Change("forged kind " + kind, "cognitions", JsonSerializer.Serialize(new[] { new { kind, quote = "她" } }));
        foreach (var quote in new[] { "", " ", "不存在的原文", "她没有答应替用户出门，只想先把这幅画收好。 ", new string('画', 321) })
            yield return Change("bad quote", "cognitions", JsonSerializer.Serialize(new[] { new { kind = "CharacterFiction", quote } }));
        yield return Change("quote extra origin", "cognitions", """[{"kind":"CharacterFiction","quote":"她","origin":"UserMessageEvidence"}]""");
        yield return Change("quote wrong type", "cognitions", """[{"kind":"CharacterFiction","quote":1}]""");
        yield return Change("quote missing kind", "cognitions", """[{"quote":"她"}]""");
        yield return Change("duplicate nested field", "cognitions", """[{"kind":"CharacterFiction","kind":"Proposal","quote":"她"}]""");
        foreach (var domain in new[] { "canon", "intimacy", "Scene", "" })
            yield return Change("unknown domain " + domain, "changes", JsonSerializer.Serialize(new[] { new { domain, text = "变化" } }));
        yield return Change("numeric state", "changes", """[{"domain":"mood","text":0.8}]""");
        yield return Change("empty state", "changes", """[{"domain":"scene","text":""}]""");
        yield return Change("whitespace motive", "changes", """[{"domain":"motive","text":" "}]""");
        yield return Change("duplicate domain", "changes", """[{"domain":"scene","text":"窗边"},{"domain":"scene","text":"门边"}]""");
        yield return Change("extra numeric authority", "changes", """[{"domain":"relationship","text":"更熟悉","value":1}]""");
        yield return Change("long state", "changes", JsonSerializer.Serialize(new[] { new { domain = "scene", text = new string('画', 321) } }));
        foreach (var field in new[] { "afterSeconds", "ttlSeconds" })
            foreach (var value in new[] { "59", "0", "-1", "2147483648", "60.5", "\"60\"", "null" })
            { var item = Intention(); item[field] = JsonNode.Parse(value); yield return Change(field + value, "intentions", new JsonArray(item).ToJsonString()); }
        yield return Change("after too large", "intentions", new JsonArray(Intention(604801)).ToJsonString());
        yield return Change("ttl too large", "intentions", new JsonArray(Intention(ttl: 86401)).ToJsonString());
        foreach (var topic in new[] { "", " ", new string('画', 161) })
        { var item = Intention(); item["topic"] = topic; yield return Change("invalid topic", "intentions", new JsonArray(item).ToJsonString()); }
        foreach (var field in new[] { "intentId", "instanceId", "sourceCommitId", "dueAt", "recipient", "proactiveSendPermitted" })
        { var item = Intention(); item[field] = "forged"; yield return Change("intent authority " + field, "intentions", new JsonArray(item).ToJsonString()); }
        foreach (var pair in new[] { ("cognitions", 7), ("changes", 5), ("intentions", 4) })
        { var items = new JsonArray(Enumerable.Range(0, pair.Item2).Select(_ => (JsonNode)new JsonObject()).ToArray()); yield return Change("capacity " + pair.Item1, pair.Item1, items.ToJsonString()); }
        { var node = Proposal(); node["prose"] = "她看画，她收画。"; node["cognitions"] = new JsonArray(new JsonObject { ["kind"] = "CharacterFiction", ["quote"] = "她" }); yield return ["ambiguous quote", node.ToJsonString()]; }
        { var node = Proposal(); node["prose"] = "aaa"; node["cognitions"] = new JsonArray(new JsonObject { ["kind"] = "CharacterFiction", ["quote"] = "aa" }); yield return ["overlapping quote", node.ToJsonString()]; }
        { var node = Proposal("deferred"); yield return ["deferred without intent", node.ToJsonString()]; }
        { var node = Proposal("deferred"); node["prose"] = "她说：「提前发送」"; node["intentions"] = new JsonArray(Intention()); yield return ["deferred premature speech", node.ToJsonString()]; }
        yield return ["duplicate top field", Proposal().ToJsonString().Replace("\"version\":2", "\"version\":2,\"version\":2", StringComparison.Ordinal)];
    }

    [Fact]
    public async Task V2_keeps_the_existing_binder_authoritative_for_ambiguous_spoken_text()
    {
        var node = Proposal("immediate"); node["prose"] = "先收画。她说：「先收画。」";
        var call = Call();
        var result = await new ModelNarrator(new RecordingModel(node.ToJsonString()), 2).ProposeAsync(call, Token);
        var draft = Assert.IsType<NarrativeDraft>(result.Draft);
        Assert.Equal("先收画。", Assert.Single(draft.Actions).ProseQuote);
        Assert.Equal(NarrativeContractReason.ActionBindingAmbiguous,
            Assert.Single(NarrativeDraftValidator.Validate(NarrativeContent.From(draft), call.Request)).Reason);
    }

    [Fact]
    public async Task Intention_time_overflow_rejects_the_whole_proposal_instead_of_partially_registering_it()
    {
        var node = Proposal("deferred"); node["intentions"] = new JsonArray(Intention());
        var result = await new ModelNarrator(new RecordingModel(node.ToJsonString()), 2)
            .ProposeAsync(Call(issuedAt: DateTimeOffset.MaxValue.AddSeconds(-30)), Token);
        Assert.Equal(NarratorOutcomeKind.MalformedResponse, result.Kind);
        Assert.Equal("narrator_intention_time_invalid", result.Detail);
        Assert.Null(result.Draft);
    }

    [Fact]
    public async Task V1_and_v2_are_explicitly_separate_and_unsupported_versions_never_call_a_model()
    {
        var v1 = """{"prose":"她收起画笔。","mode":"silence","perceivedSeqs":[]}""";
        Assert.Equal(NarratorOutcomeKind.MalformedResponse,
            (await new ModelNarrator(new RecordingModel(Proposal().ToJsonString())).ProposeAsync(Call(1), Token)).Kind);
        Assert.Equal(NarratorOutcomeKind.MalformedResponse,
            (await new ModelNarrator(new RecordingModel(v1), 2).ProposeAsync(Call(), Token)).Kind);
        var model = new RecordingModel(v1);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ModelNarrator(model, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => ModelNarrator.RulesForVersion(0));
        Assert.Equal(ModelNarrator.OutputRules, ModelNarrator.RulesForVersion(1));
        Assert.Equal(0, model.Calls);
    }

    private static NarrativeContextPayloads Payload(NarrativeRequest request, int version = 2) => new()
    {
        Identity = "合成角色：正在收拾画具。", OutputRules = ModelNarrator.RulesForVersion(version),
        CurrentEvent = new NarrativeContextUnit("event:current", request.ConversationId,
            request.RequiresInput ? "[seq=7] 我回来继续聊。" : "宿主场景事件，没有新用户输入。"),
        Budget = new ContextBudget(ContextTokens: 8192, OutputTokens: 512),
    };
    private static NarratorCall Call(int version = 2, NarrativeTriggerKind trigger = NarrativeTriggerKind.UserInput, bool withInput = true,
        DateTimeOffset? issuedAt = null)
    {
        var request = new NarrativeRequest
        {
            InstanceId = CharacterInstanceId.Create("instance-v2-tests"), ConversationId = "synthetic-room", BatchId = "synthetic-batch",
            Inputs = withInput ? [new InputRef(7, "actual-message", "synthetic-room")] : [], Trigger = trigger,
            RequiresInput = withInput, StoryVersion = 9, DeletionEpoch = 3, OwnershipEpoch = 5, IssuedByWriter = "host",
            ProcessedThroughAtIssue = new ProcessedThroughSeq(6), IssuedAtUtc = issuedAt ?? Issued,
        };
        var assembly = new NarrativeContextCompiler().Compile(request, Payload(request, version));
        Assert.True(assembly.Accepted, assembly.Detail);
        var budget = new NarratorCallBudget(); budget.Consume();
        return new NarratorCall { Request = request, Assembly = assembly, Budget = budget };
    }
    private sealed class RecordingModel(string raw) : IChatModel
    {
        public ModelProfile Profile => new() { Id = "synthetic-v2", DisplayName = "synthetic-v2", MaxOutputTokens = 1024 };
        public int Calls { get; private set; }
        public ChatRequestOptions? Options { get; private set; }
        public string Prompt { get; private set; } = "";
        public IReadOnlyList<ChatMessage>? Messages { get; private set; }
        public async IAsyncEnumerable<string> StreamAsync(string prompt, IReadOnlyList<ChatMessage> messages, IReadOnlyList<string>? images,
            ChatRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++; Options = options; Prompt = prompt; Messages = messages;
            await Task.Yield(); cancellationToken.ThrowIfCancellationRequested();
            yield return raw;
        }
    }
}
