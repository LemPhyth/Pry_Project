using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Pry.Core.Abstractions;
using Pry.Core.Models;

namespace Pry.Core.Inference;

/// <summary>
/// 空档窗口默认取 <see cref="ProviderTimeouts.ResponseStreamIdle"/>；之所以留成构造参数而不是常量，
/// 是因为"服务端不回也不关时要多久才报错"这条判据必须能在测试里被观察到。
/// </summary>
public sealed class OpenAiCompatibleChatModel(HttpClient httpClient, ModelProfile profile,
    TimeSpan? streamIdleWindow = null) : IChatModel
{
    private readonly TimeSpan idleWindow = streamIdleWindow ?? ProviderTimeouts.ResponseStreamIdle;

    public ModelProfile Profile => profile;

    public async IAsyncEnumerable<string> StreamAsync(string systemPrompt, IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<string>? imagePaths, ChatRequestOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (options?.StructuredNarrative == true && options.NarrativeProposalVersion is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(options), "Unsupported narrative proposal version.");
        var localLlama = profile.Provider == "local-llama";
        var deepSeek = !localLlama && Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var endpoint)
            && endpoint.Scheme == Uri.UriSchemeHttps
            && string.Equals(endpoint.Host, "api.deepseek.com", StringComparison.OrdinalIgnoreCase);
        var thinking = options?.EnableThinking ?? profile.EnableThinking;
        var payloadMessages = new List<object> { new { role = "system", content = systemPrompt } };
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System) continue;
            var role = message.Role == ChatRole.User ? "user" : "assistant";
            if (message == messages.LastOrDefault() && imagePaths is { Count: > 0 } && profile.Capabilities.Vision)
            {
                var content = new List<object> { new { type = "text", text = message.Content } };
                foreach (var imagePath in imagePaths)
                {
                    var mime = Path.GetExtension(imagePath).ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/jpeg" };
                    var data = Convert.ToBase64String(await File.ReadAllBytesAsync(imagePath, cancellationToken));
                    content.Add(new { type = "image_url", image_url = new { url = $"data:{mime};base64,{data}" } });
                }
                payloadMessages.Add(new { role, content });
            }
            else payloadMessages.Add(new { role, content = message.Content });
        }
        bool hasOptionalExtensions;
        HttpRequestMessage BuildRequest(bool includeExtensions, out bool addedOptionalExtensions)
        {
            addedOptionalExtensions = false;
            var req = new HttpRequestMessage(HttpMethod.Post, $"{profile.BaseUrl.TrimEnd('/')}/chat/completions");
            if (!string.IsNullOrWhiteSpace(profile.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.ApiKey);
            var payload = new Dictionary<string, object?>
            {
                ["model"] = profile.ModelName,
                ["messages"] = payloadMessages,
                ["stream"] = true,
                ["temperature"] = profile.Temperature,
                ["max_tokens"] = Math.Clamp(options?.MaxOutputTokens ?? profile.MaxOutputTokens,
                    1, Math.Max(1, profile.MaxOutputTokens))
            };
            if (profile.TopP is { } topP) payload["top_p"] = topP;
            if (localLlama)
            {
                payload["chat_template_kwargs"] = new { enable_thinking = thinking };
                if (profile.TopK is { } topK) payload["top_k"] = topK;
                if (profile.MinP is { } minP) payload["min_p"] = minP;
                if (profile.RepetitionPenalty is { } repetitionPenalty) payload["repetition_penalty"] = repetitionPenalty;
            }
            if (!deepSeek && profile.PresencePenalty is { } presencePenalty) payload["presence_penalty"] = presencePenalty;
            if (includeExtensions)
            {
                if (deepSeek)
                {
                    payload["thinking"] = new { type = thinking ? "enabled" : "disabled" };
                    addedOptionalExtensions = true;
                }
                if (deepSeek || options?.UsageObserver is not null)
                {
                    payload["stream_options"] = new { include_usage = true };
                    addedOptionalExtensions = true;
                }
                // llama.cpp's schema grammar can deadlock the final-content phase of reasoning models.
                // The planning prompt still requests JSON; keep server-side schema enforcement for instruct models.
                if (options?.StructuredReplyPlan == true && !thinking)
                {
                    payload["response_format"] = ReplyPlanResponseFormat.Value;
                    addedOptionalExtensions = true;
                }
                if (options?.StructuredNarrative == true && localLlama && !thinking)
                {
                    payload["response_format"] = options.NarrativeProposalVersion == 2 ? NarrativeResponseFormatV2 : NarrativeResponseFormat;
                    addedOptionalExtensions = true;
                }
                if (!localLlama && (options?.StructuredNarrative == true && (deepSeek || !thinking)
                    || deepSeek && options?.StructuredReplyPlan == true))
                {
                    payload["response_format"] = new { type = "json_object" };
                    addedOptionalExtensions = true;
                }
            }
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            return req;
        }
        HttpResponseMessage response;
        using (var request = BuildRequest(includeExtensions: true, out hasOptionalExtensions))
        {
            try
            {
                response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (Exception ex)
            {
                throw Classify(ex, cancellationToken);
            }
        }
        if (!localLlama && response.StatusCode == System.Net.HttpStatusCode.BadRequest && hasOptionalExtensions)
        {
            var initialError = await FromErrorResponseAsync(response, cancellationToken);
            if (initialError.Code != ProviderErrorCodes.ContextOverflow)
            {
                response.Dispose();
                using var fallbackRequest = BuildRequest(includeExtensions: false, out _);
                try
                {
                    response = await httpClient.SendAsync(fallbackRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                }
                catch (Exception ex)
                {
                    throw Classify(ex, cancellationToken);
                }
            }
            else
            {
                response.Dispose();
                throw initialError;
            }
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await FromErrorResponseAsync(response, cancellationToken);

            Stream stream;
            try { stream = await response.Content.ReadAsStreamAsync(cancellationToken); }
            catch (Exception ex) { throw Classify(ex, cancellationToken); }
            await using var ownedStream = stream;
            using var reader = new StreamReader(stream);
            var events = new BoundedSseReader(reader);
            ChatUsageReport? reportedUsage = null;
            var hasContent = false;
            var finishedChoice = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? json;
                try
                {
                    json = await ReadDataEventAsync(events, cancellationToken);
                }
                catch (Exception ex)
                {
                    throw Classify(ex, cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (json is null)
                {
                    if (finishedChoice && hasContent) yield break;
                    throw Invalid("Stream ended before its completion marker.");
                }
                if (json == "[DONE]")
                {
                    if (!hasContent) throw Invalid("Stream completed without non-whitespace content.");
                    yield break;
                }
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(json);
                }
                catch (JsonException)
                {
                    // Provider drafts and hidden reasoning must never be copied into diagnostics.
                    throw Invalid("Malformed SSE JSON.");
                }
                using var ownedDocument = document;
                // Billing is independent of whether the final content is usable (length, refusal, bad shape).
                // A valid provider usage report must survive that later failure.
                var frameUsage = ParseUsage(document.RootElement);
                if (frameUsage is { } usage && reportedUsage != usage)
                {
                    reportedUsage = usage;
                    // The host owns persistence. Do not swallow an observer failure or retry a request.
                    options?.UsageObserver?.Invoke(usage);
                }
                var frame = ParseFrame(document.RootElement);
                if (finishedChoice && !string.IsNullOrEmpty(frame.Content))
                    throw Invalid("Content followed a terminal choice.");
                finishedChoice |= frame.Finished;
                if (!string.IsNullOrEmpty(frame.Content))
                {
                    hasContent |= !string.IsNullOrWhiteSpace(frame.Content);
                    yield return frame.Content;
                }
            }
        }
    }

    // Constrain shape only. The model still chooses silence or speech and supplies every word;
    // the host's perception, prose binding and delivery validation remain authoritative.
    private static readonly object NarrativeResponseFormat = new
    {
        type = "json_schema",
        json_schema = new
        {
            name = "narrative_proposal", strict = true,
            schema = new
            {
                type = "object", additionalProperties = false,
                required = new[] { "mode", "prose", "perceivedSeqs" },
                properties = new
                {
                    mode = new { type = "string", @enum = new[] { "immediate", "silence" } },
                    prose = new { type = "string", minLength = 1 },
                    perceivedSeqs = new { type = "array", items = new { type = "integer" }, maxItems = 64 }
                }
            }
        }
    };

    private static readonly object NarrativeResponseFormatV2 = new
    {
        type = "json_schema",
        json_schema = new
        {
            name = "narrative_proposal_v2", strict = true,
            schema = new
            {
                type = "object", additionalProperties = false,
                required = new[] { "version", "prose", "mode", "perceivedSeqs", "cognitions", "changes", "intentions" },
                properties = new
                {
                    version = new { type = "integer", @enum = new[] { 2 } },
                    prose = new { type = "string", minLength = 1 },
                    mode = new { type = "string", @enum = new[] { "immediate", "silence", "deferred" } },
                    perceivedSeqs = new { type = "array", items = new { type = "integer" }, maxItems = 64 },
                    cognitions = new
                    {
                        type = "array", maxItems = 6,
                        items = new
                        {
                            type = "object", additionalProperties = false, required = new[] { "kind", "quote" },
                            properties = new
                            {
                                kind = new { type = "string", @enum = new[] { "CharacterFiction", "CharacterBelief", "Proposal" } },
                                quote = new { type = "string", minLength = 1, maxLength = 320 },
                            },
                        },
                    },
                    changes = new
                    {
                        type = "array", maxItems = 4,
                        items = new
                        {
                            type = "object", additionalProperties = false, required = new[] { "domain", "text" },
                            properties = new
                            {
                                domain = new { type = "string", @enum = new[] { "scene", "mood", "motive", "relationship" } },
                                text = new { type = "string", maxLength = 320 },
                            },
                        },
                    },
                    intentions = new
                    {
                        type = "array", maxItems = 3,
                        items = new
                        {
                            type = "object", additionalProperties = false, required = new[] { "topic", "afterSeconds", "ttlSeconds" },
                            properties = new
                            {
                                topic = new { type = "string", minLength = 1, maxLength = 160 },
                                afterSeconds = new { type = "integer", minimum = 60, maximum = 604800 },
                                ttlSeconds = new { type = "integer", minimum = 60, maximum = 86400 },
                            },
                        },
                    },
                },
            },
        },
    };

    /// <summary>读取空档上限内的单行；空档超限归类为超时，调用方取消仍按取消传播。</summary>
    private async Task<string?> ReadLineWithIdleAsync(BoundedSseReader reader, CancellationToken cancellationToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(idleWindow);
        try
        {
            return await reader.ReadLineAsync(idle.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw ModelProviderError.StreamIdle(idleWindow, profile.ModelName);
        }
    }

    private async Task<string?> ReadDataEventAsync(BoundedSseReader reader, CancellationToken token)
    {
        var data = new StringBuilder();
        while (true)
        {
            var line = await ReadLineWithIdleAsync(reader, token);
            if (line is null) return data.Length > 0 ? data.ToString() : null;
            if (line.Length == 0)
            {
                if (data.Length > 0) return data.ToString();
                continue;
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var value = line.AsMemory(5);
            if (value.Span.StartsWith(" ")) value = value[1..];
            if (data.Length + value.Length + 1 > BoundedSseReader.MaximumFrameCharacters)
                throw Invalid("SSE event exceeded its size limit.");
            if (data.Length > 0) data.Append('\n');
            data.Append(value.Span);
        }
    }

    private ChatUsageReport? ParseUsage(JsonElement root)
    {
        RequireObject(root);
        if (!root.TryGetProperty("usage", out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        var hasPrompt = TryUsageValue(value, "prompt_tokens", out var prompt);
        var hasCompletion = TryUsageValue(value, "completion_tokens", out var completion);
        var hasTotal = TryUsageValue(value, "total_tokens", out var total);
        if (!hasPrompt && !hasCompletion && !hasTotal) return null;
        var sum = prompt <= long.MaxValue - completion ? prompt + completion : long.MaxValue;
        var normalizedTotal = hasTotal && (total >= sum || (!hasPrompt && !hasCompletion)) ? total : sum;
        return new(prompt, completion, normalizedTotal);
    }

    private StreamFrame ParseFrame(JsonElement root)
    {
        if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            throw StreamError(error);
        if (!root.TryGetProperty("choices", out var choices))
            return new(null, false);
        if (choices.ValueKind != JsonValueKind.Array)
            throw Invalid("Invalid stream choices.");
        if (choices.GetArrayLength() == 0) return new(null, false);
        var choice = choices[0];
        RequireObject(choice);
        if (choice.TryGetProperty("index", out var index)
            && (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var number) || number != 0))
            throw Invalid("Unexpected choice index.");
        var finished = false;
        if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind != JsonValueKind.Null)
        {
            if (reason.ValueKind != JsonValueKind.String) throw Invalid("Invalid finish reason.");
            var reasonText = reason.GetString();
            if (!string.IsNullOrEmpty(reasonText))
            {
                if (reasonText is not ("stop" or "end_turn" or "eos"))
                    throw Invalid("Generation did not finish with a complete text answer.");
                finished = true;
            }
        }
        if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind == JsonValueKind.Null)
            return new(null, finished);
        RequireObject(delta);
        if (delta.TryGetProperty("tool_calls", out var tools) && tools.ValueKind != JsonValueKind.Null
            && (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() > 0))
            throw Invalid("Tool calls are not supported by this text request.");
        if (!delta.TryGetProperty("content", out var content) || content.ValueKind == JsonValueKind.Null)
            return new(null, finished);
        if (content.ValueKind != JsonValueKind.String) throw Invalid("Content delta was not text.");
        return new(content.GetString(), finished);
    }

    private static bool TryUsageValue(JsonElement usage, string name, out long number)
    {
        number = 0;
        return usage.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out number)
            && number >= 0;
    }

    private void RequireObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("Expected an object in the stream frame.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) throw Invalid("Duplicate property in the stream frame.");
    }

    private ModelProviderException StreamError(JsonElement error)
    {
        var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        if (code is null && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("type", out field)
            && field.ValueKind == JsonValueKind.String) code = field.GetString();
        var status = code switch
        {
            "invalid_api_key" or "authentication_error" => System.Net.HttpStatusCode.Unauthorized,
            "rate_limit_exceeded" or "rate_limit_error" => System.Net.HttpStatusCode.TooManyRequests,
            "context_length_exceeded" => System.Net.HttpStatusCode.BadRequest,
            "server_error" or "insufficient_system_resource" => System.Net.HttpStatusCode.ServiceUnavailable,
            _ => System.Net.HttpStatusCode.OK
        };
        // Only a recognized code is used for classification, never the provider's private message.
        return ModelProviderError.FromStatus(status,
            code == "context_length_exceeded" ? code : "Provider reported a stream error.", null, profile.ModelName);
    }

    private ModelProviderException Invalid(string reason) => ModelProviderError.InvalidResponse(reason, profile.ModelName);
    private sealed record StreamFrame(string? Content, bool Finished);

    private sealed class BoundedSseReader(StreamReader reader)
    {
        internal const int MaximumFrameCharacters = 256 * 1024;
        private const int MaximumStreamCharacters = 4 * 1024 * 1024;
        private readonly char[] _buffer = new char[4096];
        private int _offset, _count, _received;
        private bool _skipLf;

        public async Task<string?> ReadLineAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var line = new StringBuilder();
            while (true)
            {
                if (_offset == _count)
                {
                    _count = await reader.ReadAsync(_buffer.AsMemory(), token);
                    _offset = 0;
                    if (_count == 0) return line.Length == 0 ? null : line.ToString();
                    _received += _count;
                    if (_received > MaximumStreamCharacters) throw ModelProviderError.InvalidResponse("SSE stream exceeded its size limit.");
                }
                var character = _buffer[_offset++];
                if (_skipLf)
                {
                    _skipLf = false;
                    if (character == '\n') continue;
                }
                if (character is '\r' or '\n')
                {
                    _skipLf = character == '\r';
                    return line.ToString();
                }
                if (line.Length >= MaximumFrameCharacters) throw ModelProviderError.InvalidResponse("SSE line exceeded its size limit.");
                line.Append(character);
            }
        }
    }

    /// <summary>错误体只取有界片段并遮掉本 Profile 的密钥：Provider 会把请求头回显在错误里。</summary>
    private async Task<ModelProviderException> FromErrorResponseAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string? body;
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(idleWindow);
            body = await ReadBoundedAsync(response, idle.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The status is already known; an optional error body cannot keep the request alive.
            body = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            body = null;
        }
        var failure = ModelProviderError.FromStatus(response.StatusCode,
            body is null ? null : LlamaServerManager.RedactSecret(body, profile.ApiKey),
            response.Headers.RetryAfter?.Delta, profile.ModelName);
        return new(failure.Code, failure.SafeMessage, failure.Retryable, failure.RetryAfter,
            $"Provider HTTP status {(int)response.StatusCode}; response body omitted.");
    }

    private static async Task<string?> ReadBoundedAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream);
        var buffer = new char[ModelProviderError.MaximumDiagnosticCharacters];
        var read = 0;
        while (read < buffer.Length)
        {
            var received = await reader.ReadAsync(buffer.AsMemory(read), token);
            if (received == 0) break;
            read += received;
        }
        return read <= 0 ? string.Empty : new string(buffer, 0, read);
    }

    private Exception Classify(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        // 调用方取消必须原样传播。运行态是按 OperationCanceledException 把这一轮判成"被打断"的，
        // 这里改成包装类型就会把用户主动停止记成模型故障（Failed + provider_cancelled）。
        OperationCanceledException when cancellationToken.IsCancellationRequested => exception,
        ModelProviderException provider => provider,
        _ => SafeTransportFailure(exception, cancellationToken)
    };

    private ModelProviderException SafeTransportFailure(Exception exception, CancellationToken token)
    {
        var failure = ModelProviderError.FromException(exception, token.IsCancellationRequested, profile.ModelName);
        return new(failure.Code, failure.SafeMessage, failure.Retryable, failure.RetryAfter,
            $"Provider transport failure ({exception.GetType().Name}).");
    }

    private static class ReplyPlanResponseFormat
    {
        public static readonly object Value = new
        {
            type = "json_schema",
            json_schema = new
            {
                name = "reply_plan",
                strict = true,
                schema = new
                {
                    type = "object",
                    properties = new
                    {
                        messages = new
                        {
                            type = "array",
                            minItems = 1,
                            maxItems = 6,
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    type = new { type = "string", @enum = new[] { "text", "sticker" } },
                                    content = new { type = new[] { "string", "null" } },
                                    stickerId = new { type = new[] { "string", "null" } }
                                },
                                required = new[] { "type", "content", "stickerId" },
                                additionalProperties = false
                            }
                        }
                    },
                    required = new[] { "messages" },
                    additionalProperties = false
                }
            }
        };
    }
}
