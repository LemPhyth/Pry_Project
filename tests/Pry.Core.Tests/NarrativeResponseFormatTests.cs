using System.Net;
using System.Text;
using System.Text.Json;
using Pry.Core.Inference;
using Pry.Core.Models;
using Xunit;

namespace Pry.Core.Tests;

public sealed class NarrativeResponseFormatTests
{
    [Theory]
    [InlineData("local-llama", false, null, true, "json_schema")]
    [InlineData("local-llama", true, false, true, "json_schema")]
    [InlineData("local-llama", false, true, true, null)]
    [InlineData("local-llama", true, null, true, null)]
    [InlineData("openai-compatible", false, null, true, "json_object")]
    [InlineData("openai-compatible", true, false, true, "json_object")]
    [InlineData("openai-compatible", false, true, true, null)]
    [InlineData("local-llama", false, null, false, null)]
    public async Task Narrative_grammar_is_opt_in_and_uses_json_schema_locally_and_json_object_remotely(
        string provider, bool profileThinking, bool? requestThinking, bool narrative, string? expectedType)
    {
        using var payload = await CaptureAsync(provider, profileThinking, new ChatRequestOptions(
            StructuredNarrative: narrative, EnableThinking: requestThinking, MaxOutputTokens: 32));
        Assert.Equal(expectedType is not null, payload.RootElement.TryGetProperty("response_format", out var format));
        if (expectedType is not null)
        {
            Assert.Equal(expectedType, format.GetProperty("type").GetString());
            if (expectedType == "json_schema")
                Assert.Equal("narrative_proposal", format.GetProperty("json_schema").GetProperty("name").GetString());
        }
        if (provider == "local-llama")
            Assert.Equal(requestThinking ?? profileThinking,
                payload.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        else Assert.False(payload.RootElement.TryGetProperty("chat_template_kwargs", out _));
        Assert.Equal(32, payload.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task Default_options_keep_legacy_calls_free_of_the_new_narrative_schema()
    {
        Assert.False(new ChatRequestOptions().StructuredNarrative);
        using var payload = await CaptureAsync("local-llama", false, null);
        Assert.False(payload.RootElement.TryGetProperty("response_format", out _));
    }

    [Fact]
    public async Task Local_narrative_schema_is_one_closed_object_and_leaves_prose_binding_to_the_host_parser()
    {
        using var payload = await CaptureAsync("local-llama", false, new ChatRequestOptions(StructuredNarrative: true));
        var format = payload.RootElement.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        var contract = format.GetProperty("json_schema");
        Assert.True(contract.GetProperty("strict").GetBoolean());
        var shape = contract.GetProperty("schema");
        Assert.Equal("object", shape.GetProperty("type").GetString());
        Assert.False(shape.GetProperty("additionalProperties").GetBoolean());
        Assert.False(shape.TryGetProperty("anyOf", out _));
        Assert.Equal(new[] { "mode", "prose", "perceivedSeqs" },
            shape.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray());
        var properties = shape.GetProperty("properties");
        Assert.Equal(3, properties.EnumerateObject().Count());
        Assert.Equal(new[] { "immediate", "silence" }, properties.GetProperty("mode").GetProperty("enum")
            .EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal("string", properties.GetProperty("prose").GetProperty("type").GetString());
        Assert.Equal(1, properties.GetProperty("prose").GetProperty("minLength").GetInt32());
        Assert.False(properties.GetProperty("prose").TryGetProperty("pattern", out _));
        var perception = properties.GetProperty("perceivedSeqs");
        Assert.Equal("array", perception.GetProperty("type").GetString());
        Assert.Equal("integer", perception.GetProperty("items").GetProperty("type").GetString());
        Assert.Equal(64, perception.GetProperty("maxItems").GetInt32());
    }

    [Theory]
    [InlineData("local-llama")]
    [InlineData("openai-compatible")]
    public async Task Existing_reply_plan_schema_retains_its_name_and_message_shape_when_narrative_is_not_requested(string provider)
    {
        using var payload = await CaptureAsync(provider, false, new ChatRequestOptions(StructuredReplyPlan: true));
        var contract = payload.RootElement.GetProperty("response_format").GetProperty("json_schema");
        Assert.Equal("reply_plan", contract.GetProperty("name").GetString());
        var schema = contract.GetProperty("schema");
        Assert.False(schema.TryGetProperty("anyOf", out _));
        var properties = schema.GetProperty("properties");
        Assert.False(properties.TryGetProperty("prose", out _));
        var messages = properties.GetProperty("messages");
        Assert.Equal("array", messages.GetProperty("type").GetString());
        Assert.Equal(1, messages.GetProperty("minItems").GetInt32());
        Assert.Equal(6, messages.GetProperty("maxItems").GetInt32());
        Assert.Equal("object", messages.GetProperty("items").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(37, 37)]
    [InlineData(10000, 128)]
    public async Task Grammar_does_not_expand_token_caps_or_discard_sampling_and_message_roles(int requested, int expected)
    {
        using var payload = await CaptureAsync("local-llama", false,
            new ChatRequestOptions(StructuredNarrative: true, MaxOutputTokens: requested));
        var root = payload.RootElement;
        Assert.Equal(expected, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal(.4, root.GetProperty("temperature").GetDouble());
        Assert.Equal(.9, root.GetProperty("top_p").GetDouble());
        Assert.Equal(20, root.GetProperty("top_k").GetInt32());
        Assert.True(root.GetProperty("stream").GetBoolean());
        var messages = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("system-rule", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("current-event", messages[1].GetProperty("content").GetString());
    }

    private static async Task<JsonDocument> CaptureAsync(string provider, bool thinking, ChatRequestOptions? options)
    {
        using var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var model = new OpenAiCompatibleChatModel(client, new ModelProfile
        {
            Id = "serialized-narrator", DisplayName = "serialized-narrator", ModelName = "serialized-narrator",
            Provider = provider, BaseUrl = "http://127.0.0.1:1/v1", EnableThinking = thinking,
            MaxOutputTokens = 128, Temperature = .4, TopP = .9, TopK = 20,
        });
        await foreach (var _ in model.StreamAsync("system-rule",
            [new ChatMessage(1, "room", ChatRole.User, "current-event", DateTimeOffset.UtcNow)], null,
            options, TestContext.Current.CancellationToken)) { }
        Assert.Equal(1, handler.Calls);
        return JsonDocument.Parse(handler.Body);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string Body { get; private set; } = "";
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++; Body = await request.Content!.ReadAsStringAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"synthetic response\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }
}
