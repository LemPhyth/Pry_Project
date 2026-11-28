using System.Net;
using System.Text;
using System.Text.Json;
using Pry.Core.Inference;
using Pry.Core.Models;
using Xunit;

namespace Pry.Core.Tests;

public sealed class NarrativeProposalVersionTests
{
    [Fact]
    public async Task V2_local_schema_has_exact_bounded_closed_candidates_without_authority_fields()
    {
        using var handler = new CaptureHandler();
        await Invoke(handler, "local-llama", "http://127.0.0.1:1/v1", new(StructuredNarrative: true)
            { NarrativeProposalVersion = 2 });
        using var json = JsonDocument.Parse(handler.Body);
        var root = json.RootElement;
        var contract = root.GetProperty("response_format").GetProperty("json_schema");
        Assert.Equal("narrative_proposal_v2", contract.GetProperty("name").GetString());
        Assert.True(contract.GetProperty("strict").GetBoolean());
        var shape = contract.GetProperty("schema");
        Closed(shape, "version", "prose", "mode", "perceivedSeqs", "cognitions", "changes", "intentions");
        var props = shape.GetProperty("properties");
        Assert.Equal(2, Assert.Single(props.GetProperty("version").GetProperty("enum").EnumerateArray()).GetInt32());
        Assert.Equal(new[] { "immediate", "silence", "deferred" }, props.GetProperty("mode").GetProperty("enum")
            .EnumerateArray().Select(x => x.GetString()));
        var cogs = props.GetProperty("cognitions"); Assert.Equal(6, cogs.GetProperty("maxItems").GetInt32());
        Closed(cogs.GetProperty("items"), "kind", "quote");
        var cogProps = cogs.GetProperty("items").GetProperty("properties");
        Assert.Equal(new[] { "CharacterFiction", "CharacterBelief", "Proposal" }, cogProps.GetProperty("kind").GetProperty("enum")
            .EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(320, cogProps.GetProperty("quote").GetProperty("maxLength").GetInt32());
        var changes = props.GetProperty("changes"); Assert.Equal(4, changes.GetProperty("maxItems").GetInt32());
        Closed(changes.GetProperty("items"), "domain", "text");
        Assert.Equal(320, changes.GetProperty("items").GetProperty("properties").GetProperty("text").GetProperty("maxLength").GetInt32());
        var intents = props.GetProperty("intentions"); Assert.Equal(3, intents.GetProperty("maxItems").GetInt32());
        Closed(intents.GetProperty("items"), "topic", "afterSeconds", "ttlSeconds");
        var intentProps = intents.GetProperty("items").GetProperty("properties");
        Assert.Equal(160, intentProps.GetProperty("topic").GetProperty("maxLength").GetInt32());
        Assert.Equal(60, intentProps.GetProperty("afterSeconds").GetProperty("minimum").GetInt32());
        Assert.Equal(604800, intentProps.GetProperty("afterSeconds").GetProperty("maximum").GetInt32());
        Assert.Equal(60, intentProps.GetProperty("ttlSeconds").GetProperty("minimum").GetInt32());
        Assert.Equal(86400, intentProps.GetProperty("ttlSeconds").GetProperty("maximum").GetInt32());
        Assert.Equal(32, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)]
    public async Task DeepSeek_versions_keep_json_object_non_thinking_usage_and_bounded_options(int version)
    {
        using var handler = new CaptureHandler(); ChatUsageReport? usage = null;
        await Invoke(handler, "openai-compatible", "https://api.deepseek.com", new(StructuredNarrative: true)
            { NarrativeProposalVersion = version, UsageObserver = report => usage = report });
        using var json = JsonDocument.Parse(handler.Body); var root = json.RootElement;
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Single(root.GetProperty("response_format").EnumerateObject());
        Assert.Equal("disabled", root.GetProperty("thinking").GetProperty("type").GetString());
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(root.TryGetProperty("chat_template_kwargs", out _));
        Assert.False(root.TryGetProperty("top_k", out _));
        Assert.Equal(32, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal(new ChatUsageReport(3, 2, 5), usage);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("local-llama", true, null)] [InlineData("openai-compatible", true, null)]
    [InlineData("openai-compatible", false, "json_object")]
    public async Task V2_does_not_add_local_schema_to_reasoning_and_uses_json_object_for_non_thinking_remote(
        string provider, bool thinking, string? expectedType)
    {
        using var handler = new CaptureHandler();
        await Invoke(handler, provider, "http://127.0.0.1:1/v1", new(StructuredNarrative: true, EnableThinking: thinking)
            { NarrativeProposalVersion = 2 });
        using var json = JsonDocument.Parse(handler.Body);
        Assert.Equal(expectedType is not null, json.RootElement.TryGetProperty("response_format", out var format));
        if (expectedType is not null) Assert.Equal(expectedType, format.GetProperty("type").GetString());
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(0)] [InlineData(-1)] [InlineData(3)]
    public async Task Unsupported_narrative_versions_fail_before_any_http_send(int version)
    {
        using var handler = new CaptureHandler();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Invoke(handler, "local-llama", "http://127.0.0.1:1/v1",
            new(StructuredNarrative: true) { NarrativeProposalVersion = version }));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Version_option_does_not_activate_narrative_or_replace_existing_reply_plan()
    {
        Assert.Equal(1, new ChatRequestOptions().NarrativeProposalVersion);
        using var handler = new CaptureHandler();
        await Invoke(handler, "local-llama", "http://127.0.0.1:1/v1", new(StructuredReplyPlan: true)
            { NarrativeProposalVersion = 2 });
        using var json = JsonDocument.Parse(handler.Body);
        var contract = json.RootElement.GetProperty("response_format").GetProperty("json_schema");
        Assert.Equal("reply_plan", contract.GetProperty("name").GetString());
        Assert.False(contract.GetProperty("schema").GetProperty("properties").TryGetProperty("prose", out _));
    }

    private static void Closed(JsonElement element, params string[] names)
    {
        Assert.Equal("object", element.GetProperty("type").GetString());
        Assert.False(element.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(names, element.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(names.Order(StringComparer.Ordinal), element.GetProperty("properties").EnumerateObject()
            .Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.False(element.TryGetProperty("anyOf", out _));
    }
    private static async Task Invoke(CaptureHandler handler, string provider, string url, ChatRequestOptions options)
    {
        using var client = new HttpClient(handler, disposeHandler: false);
        var model = new OpenAiCompatibleChatModel(client, new ModelProfile
        {
            Id = "synthetic-version", DisplayName = "synthetic-version", Provider = provider,
            ModelName = "synthetic-version", BaseUrl = url, MaxOutputTokens = 64,
        });
        await foreach (var _ in model.StreamAsync("synthetic-system", [new ChatMessage(1, "room", ChatRole.User,
            "synthetic-current-event", DateTimeOffset.UtcNow)], null,
            options with { MaxOutputTokens = 32, EnableThinking = options.EnableThinking ?? false }, TestContext.Current.CancellationToken)) { }
    }
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string Body { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++; Body = await request.Content!.ReadAsStringAsync(token);
            return new(HttpStatusCode.OK) { Content = new StringContent(
                "data: {\"choices\":[{\"delta\":{\"content\":\"synthetic\"}}]}\n\n"
                + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":2,\"total_tokens\":5}}\n\n"
                + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }
}
