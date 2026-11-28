using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Pry.Core.Inference;
using Pry.Core.Models;
using Pry.Core.Runtime;
using Xunit;

namespace Pry.Core.Tests;

public sealed class OpenAiCompatibleProtocolTests
{
    private const string EchoedSyntheticKey = "sk-" + "test-only-secret-value";
    [Theory]
    [InlineData(false, null, "disabled")]
    [InlineData(true, null, "enabled")]
    [InlineData(true, false, "disabled")]
    [InlineData(false, true, "enabled")]
    public async Task Deepseek_uses_its_official_thinking_and_json_object_protocol(bool profileThinking,
        bool? requestedThinking, string expected)
    {
        using var handler = new StreamHandler(Text("reply") + Done);
        using var client = new HttpClient(handler);
        var model = Create(client, "https://api.deepseek.com/v1", thinking: profileThinking);
        var result = await Drain(model, new ChatRequestOptions(MaxOutputTokens: 17,
            EnableThinking: requestedThinking, StructuredNarrative: true));
        Assert.Equal("reply", result);
        using var document = JsonDocument.Parse(handler.RequestBody!);
        var body = document.RootElement;
        Assert.Equal(expected, body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
        Assert.True(body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal(17, body.GetProperty("max_tokens").GetInt32());
        foreach (var name in new[] { "chat_template_kwargs", "top_k", "min_p", "repeat_penalty", "repetition_penalty", "presence_penalty" })
            Assert.False(body.TryGetProperty(name, out _), name);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("https://API.DEEPSEEK.COM/v1", "openai-compatible", true)]
    [InlineData("https://api.deepseek.com.evil.invalid/v1", "openai-compatible", false)]
    [InlineData("https://proxy.api.deepseek.com/v1", "openai-compatible", false)]
    [InlineData("https://api.deepseek.com@other.invalid/v1", "openai-compatible", false)]
    [InlineData("http://api.deepseek.com/v1", "openai-compatible", false)]
    [InlineData("https://api.deepseek.com/v1", "local-llama", false)]
    public async Task Deepseek_capability_is_selected_only_for_the_exact_official_remote_host(string url,
        string provider, bool deepseek)
    {
        using var handler = new StreamHandler(Text("reply") + Done);
        using var client = new HttpClient(handler);
        await Drain(Create(client, url, provider), new ChatRequestOptions(StructuredNarrative: true));
        using var body = JsonDocument.Parse(handler.RequestBody!);
        Assert.Equal(deepseek, body.RootElement.TryGetProperty("thinking", out _));
    }

    [Fact]
    public async Task Generic_remote_keeps_standard_sampling_and_requests_json_object_without_llama_extensions()
    {
        using var handler = new StreamHandler(Text("reply") + Done);
        using var client = new HttpClient(handler);
        await Drain(Create(client, "https://generic.invalid/v1"), new ChatRequestOptions(StructuredNarrative: true));
        using var document = JsonDocument.Parse(handler.RequestBody!);
        var body = document.RootElement;
        Assert.Equal(.2, body.GetProperty("temperature").GetDouble());
        Assert.Equal(.9, body.GetProperty("top_p").GetDouble());
        Assert.Equal(.3, body.GetProperty("presence_penalty").GetDouble());
        Assert.Equal("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
        foreach (var field in new[] { "chat_template_kwargs", "top_k", "min_p", "repetition_penalty", "thinking" })
            Assert.False(body.TryGetProperty(field, out _), field);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Usage_supports_terminal_content_and_openai_usage_only_frames_without_becoming_text(bool usageOnly)
    {
        var terminal = usageOnly ? "{\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3,\"total_tokens\":10}}"
            : "{\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3,\"total_tokens\":10}}";
        using var handler = new StreamHandler(Text("hello") + Frame(terminal) + Done);
        using var client = new HttpClient(handler);
        List<ChatUsageReport> usage = [];
        Assert.Equal("hello", await Drain(Create(client), new ChatRequestOptions { UsageObserver = usage.Add }));
        Assert.Equal(new ChatUsageReport(7, 3, 10), Assert.Single(usage));
    }

    [Fact]
    public async Task Missing_or_null_usage_remains_unknown_and_never_becomes_an_invented_zero()
    {
        using var handler = new StreamHandler(Frame("{\"choices\":[{\"delta\":{\"content\":\"reply\"}}],\"usage\":null}") + Done);
        using var client = new HttpClient(handler);
        List<ChatUsageReport> usage = [];
        Assert.Equal("reply", await Drain(Create(client), new ChatRequestOptions { UsageObserver = usage.Add }));
        Assert.Empty(usage);
    }

    [Fact]
    public async Task Repeated_usage_is_deduplicated_and_updated_cumulative_usage_keeps_the_latest_report()
    {
        using var sameHandler = new StreamHandler(Text("reply") + Usage(4, 2, 6) + Usage(4, 2, 6) + Done);
        using var sameClient = new HttpClient(sameHandler);
        List<ChatUsageReport> sameObserved = [];
        Assert.Equal("reply", await Drain(Create(sameClient), new ChatRequestOptions { UsageObserver = sameObserved.Add }));
        Assert.Equal(new ChatUsageReport(4, 2, 6), Assert.Single(sameObserved));
        Assert.Equal(1, sameHandler.Calls);

        using var updatedHandler = new StreamHandler(Text("reply") + Usage(4, 2, 6) + Usage(4, 5, 9) + Done);
        using var updatedClient = new HttpClient(updatedHandler);
        List<ChatUsageReport> updatedObserved = [];
        Assert.Equal("reply", await Drain(Create(updatedClient), new ChatRequestOptions { UsageObserver = updatedObserved.Add }));
        Assert.Equal(new ChatUsageReport(4, 5, 9), updatedObserved.Last());
        Assert.Equal(1, updatedHandler.Calls);
    }

    public static TheoryData<string> IgnorableMalformedUsage => new()
    {
        "{}", "[]", "1",
        "{\"prompt_tokens\":-1,\"completion_tokens\":-2,\"total_tokens\":-3}",
        "{\"prompt_tokens\":\"1\",\"completion_tokens\":\"2\",\"total_tokens\":\"3\"}"
    };

    [Theory, MemberData(nameof(IgnorableMalformedUsage))]
    public async Task Malformed_usage_metadata_is_ignored_without_aborting_the_spoken_reply(string usage)
    {
        using var handler = new StreamHandler(Text("reply") + Frame("{\"choices\":[],\"usage\":" + usage + "}") + Done);
        using var client = new HttpClient(handler);
        List<ChatUsageReport> observed = [];
        Assert.Equal("reply", await Drain(Create(client), new ChatRequestOptions { UsageObserver = observed.Add }));
        Assert.Empty(observed);
    }

    [Fact]
    public async Task Partial_or_mismatched_usage_totals_are_normalized_best_effort_without_aborting_reply()
    {
        using var partialHandler = new StreamHandler(Text("reply") + Frame("{\"choices\":[],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2}}") + Done);
        using var partialClient = new HttpClient(partialHandler);
        List<ChatUsageReport> partialObserved = [];
        Assert.Equal("reply", await Drain(Create(partialClient), new ChatRequestOptions { UsageObserver = partialObserved.Add }));
        Assert.Equal(new ChatUsageReport(1, 2, 3), Assert.Single(partialObserved));

        using var emptyReasonHandler = new StreamHandler(
            Frame("{\"choices\":[{\"delta\":{\"content\":\"reply\"},\"finish_reason\":\"\"}]}")
            + Frame("{\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}"));
        using var emptyReasonClient = new HttpClient(emptyReasonHandler);
        Assert.Equal("reply", await Drain(Create(emptyReasonClient)));
    }

    [Fact]
    public async Task Usage_already_received_is_not_lost_when_the_later_stream_is_truncated()
    {
        using var handler = new StreamHandler(Text("reply") + Usage(4, 2, 6));
        using var client = new HttpClient(handler);
        List<ChatUsageReport> observed = [];
        var error = await Assert.ThrowsAsync<ModelProviderException>(() => Drain(Create(client),
            new ChatRequestOptions { UsageObserver = observed.Add }));
        Assert.Equal(ProviderErrorCodes.InvalidResponse, error.Code);
        Assert.Equal(new ChatUsageReport(4, 2, 6), Assert.Single(observed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_of_buffered_frames_stays_cancelled_and_only_keeps_usage_already_observed(bool usageFirst)
    {
        using var handler = new StreamHandler((usageFirst ? Usage(4, 2, 6) : "") + Text("reply") +
            (!usageFirst ? Usage(4, 2, 6) : "") + Done);
        using var client = new HttpClient(handler);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        List<ChatUsageReport> observed = [];
        var model = Create(client);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in model.StreamAsync("synthetic", [], null,
                new ChatRequestOptions { UsageObserver = observed.Add }, cancelled.Token)) cancelled.Cancel();
        });
        if (usageFirst) Assert.Equal(new ChatUsageReport(4, 2, 6), Assert.Single(observed));
        else Assert.Empty(observed);
        Assert.Equal("reply", await Drain(model));
        Assert.Equal(2, handler.Calls); // A separately requested new round succeeds; there is no hidden retry.
    }

    [Fact]
    public async Task Observer_failure_is_not_swallowed_retried_or_mislabelled_as_a_provider_success()
    {
        using var handler = new StreamHandler(Text("reply") + Usage(1, 1, 2) + Done);
        using var client = new HttpClient(handler);
        var expected = new InvalidOperationException("Synthetic host ledger failure.");
        var calls = 0;
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => Drain(Create(client),
            new ChatRequestOptions { UsageObserver = _ => { calls++; throw expected; } }));
        Assert.Same(expected, actual);
        Assert.Equal(1, calls);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Real_zero_usage_is_reported_as_zero_and_the_observer_is_not_serialized()
    {
        using var handler = new StreamHandler(Text("reply") + Usage(0, 0, 0) + Done);
        using var client = new HttpClient(handler);
        List<ChatUsageReport> observed = [];
        var options = new ChatRequestOptions { UsageObserver = observed.Add };
        await Drain(Create(client), options);
        Assert.Equal(new ChatUsageReport(0, 0, 0), Assert.Single(observed));
        Assert.DoesNotContain("UsageObserver", JsonSerializer.Serialize(options), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData(": keepalive\n\n")]
    [InlineData("data: [DONE]\n\n")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\" \"}}]}\n\ndata: [DONE]\n\n")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n")]
    [InlineData("data: {bad-json}\n\n")]
    [InlineData("data: []\n\n")]
    [InlineData("data: {\"choices\":{}}\n\n")]
    [InlineData("data: {\"choices\":[{\"delta\":\"bad\"}]}\n\n")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":12}}]}\n\n")]
    [InlineData("data: {\"choices\":[{\"index\":\"0\",\"delta\":{\"content\":\"reply\"}}]}\n\n")]
    [InlineData("data: {\"choices\":[],\"choices\":[{\"delta\":{\"content\":\"reply\"}}]}\n\n")]
    public async Task Empty_malformed_or_truncated_streams_are_explicit_failures(string source)
    {
        using var handler = new StreamHandler(source);
        using var client = new HttpClient(handler);
        Assert.Equal(ProviderErrorCodes.InvalidResponse,
            (await Assert.ThrowsAsync<ModelProviderException>(() => Drain(Create(client)))).Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Sse_comments_empty_events_multiline_data_and_no_space_data_are_supported()
    {
        const string source = ": keepalive\r\ndata:\r\n\r\nevent: message\r\ndata:{\r\ndata:\"choices\":[{\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"hidden reasoning\"}}]}\r\n\r\n";
        using var handler = new StreamHandler(source + Text("visible") + Done);
        using var client = new HttpClient(handler);
        Assert.Equal("visible", await Drain(Create(client)));
    }

    [Theory]
    [InlineData("invalid_api_key", ProviderErrorCodes.Auth)]
    [InlineData("rate_limit_exceeded", ProviderErrorCodes.RateLimited)]
    [InlineData("context_length_exceeded", ProviderErrorCodes.ContextOverflow)]
    [InlineData("server_error", ProviderErrorCodes.ModelUnavailable)]
    [InlineData("unknown_error", ProviderErrorCodes.InvalidResponse)]
    public async Task Provider_error_frames_are_failures_without_exporting_private_error_text(string code, string expected)
    {
        var frame = JsonSerializer.Serialize(new { error = new { code, message = "synthetic private body " + EchoedSyntheticKey } });
        using var handler = new StreamHandler(Frame(frame) + Done);
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<ModelProviderException>(() => Drain(Create(client)));
        Assert.Equal(expected, error.Code);
        Assert.DoesNotContain("synthetic private body", error.ToString() + error.DiagnosticDetails);
        Assert.DoesNotContain(EchoedSyntheticKey, error.ToString() + error.DiagnosticDetails);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    [InlineData("tool_calls")]
    [InlineData("aborted")]
    public async Task Incomplete_or_unsupported_finish_reasons_cannot_turn_a_partial_reply_into_success(string reason)
    {
        using var handler = new StreamHandler(Text("partial") + Frame(JsonSerializer.Serialize(
            new { choices = new[] { new { delta = new { }, finish_reason = reason } } })) + Done);
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<ModelProviderException>(() => Drain(Create(client)));
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    [InlineData("tool_calls")]
    public async Task Valid_terminal_usage_is_still_reported_when_the_completion_is_unusable(string finish)
    {
        using var handler = new StreamHandler(Text("partial") + Frame(JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { }, finish_reason = finish } },
            usage = new { prompt_tokens = 8, completion_tokens = 4, total_tokens = 12 }
        })) + Done);
        using var client = new HttpClient(handler);
        List<ChatUsageReport> observed = [];
        await Assert.ThrowsAsync<ModelProviderException>(() => Drain(Create(client),
            new ChatRequestOptions { UsageObserver = observed.Add }));
        Assert.Equal(new ChatUsageReport(8, 4, 12), Assert.Single(observed));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Http_errors_and_malformed_json_do_not_export_private_bodies_or_parser_inner_exceptions()
    {
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.OK })
        {
            using var handler = new StreamHandler(status == HttpStatusCode.OK
                ? "data: {\"private\":\"synthetic sensitive draft\",BROKEN\n\n" : "synthetic sensitive draft", status);
            using var client = new HttpClient(handler);
            var error = await Assert.ThrowsAsync<ModelProviderException>(() => Drain(Create(client)));
            Assert.DoesNotContain("synthetic sensitive draft", error.ToString() + error.DiagnosticDetails);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ProviderErrorCodes.Auth)]
    [InlineData(HttpStatusCode.Forbidden, ProviderErrorCodes.Auth)]
    [InlineData(HttpStatusCode.TooManyRequests, ProviderErrorCodes.RateLimited)]
    [InlineData(HttpStatusCode.RequestTimeout, ProviderErrorCodes.Timeout)]
    public async Task Explicit_auth_limit_and_timeout_statuses_are_not_overridden_by_incidental_error_text(
        HttpStatusCode status, string expected)
    {
        using var handler = new StreamHandler("An echoed synthetic prompt mentions context length.", status);
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<ModelProviderException>(() => Drain(Create(client)));
        Assert.Equal(expected, error.Code);
        Assert.DoesNotContain("echoed synthetic", error.ToString() + error.DiagnosticDetails);
    }

    [Fact]
    public async Task Oversized_single_frames_are_rejected_before_the_entire_frame_is_buffered()
    {
        using var handler = new StreamHandler(Text(new string('x', 300_000)) + Done);
        using var client = new HttpClient(handler);
        Assert.Equal(ProviderErrorCodes.InvalidResponse,
            (await Assert.ThrowsAsync<ModelProviderException>(() => Drain(Create(client)))).Code);
    }

    [Fact]
    public async Task Factory_clients_refuse_redirects_without_contacting_the_redirect_target()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        using var destination = new TcpListener(IPAddress.Loopback, 0);
        origin.Start(); destination.Start();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var targetPort = ((IPEndPoint)destination.LocalEndpoint).Port;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var serve = Task.Run(async () =>
        {
            using var connection = await origin.AcceptTcpClientAsync(timeout.Token);
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
            var response = Encoding.ASCII.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{targetPort}/leak\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, timeout.Token);
        }, timeout.Token);
        using var client = ProviderTimeouts.CreateModelClient(localLoopback: true);
        using var response = await client.GetAsync($"http://127.0.0.1:{originPort}/", timeout.Token);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        await serve;
        Assert.False(destination.Pending());
    }

    private const string Done = "data: [DONE]\n\n";
    private static string Frame(string json) => "data: " + json + "\n\n";
    private static string Text(string text) => Frame(JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }));
    private static string Usage(long prompt, long completion, long total) => Frame(JsonSerializer.Serialize(
        new { choices = Array.Empty<object>(), usage = new { prompt_tokens = prompt, completion_tokens = completion, total_tokens = total } }));
    private static OpenAiCompatibleChatModel Create(HttpClient client, string url = "https://api.deepseek.com/v1",
        string provider = "openai-compatible", bool thinking = false) => new(client, new ModelProfile
    {
        Id = "controlled", DisplayName = "Controlled", ModelName = "deepseek-flash", Provider = provider,
        BaseUrl = url, ApiKey = "synthetic-credential", EnableThinking = thinking, MaxOutputTokens = 128,
        Temperature = .2, TopP = .9, TopK = 20, MinP = .1, PresencePenalty = .3, RepetitionPenalty = 1.1
    });
    private static async Task<string> Drain(OpenAiCompatibleChatModel model, ChatRequestOptions? options = null)
    {
        var result = new StringBuilder();
        await foreach (var text in model.StreamAsync("Produce JSON when requested.",
            [new ChatMessage(1, "synthetic", ChatRole.User, "synthetic input", DateTimeOffset.UtcNow)], null,
            options, TestContext.Current.CancellationToken)) result.Append(text);
        return result.ToString();
    }

    private sealed class StreamHandler(string content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? RequestBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++; RequestBody = await request.Content!.ReadAsStringAsync(token);
            return new(status) { Content = new StringContent(content, Encoding.UTF8, "text/event-stream") };
        }
    }
}
