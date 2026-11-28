using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Pry.Contracts;
using Pry.Core.Abstractions;
using Pry.Core.Inference;
using Pry.Core.Memory;
using Pry.Core.Models;

namespace Pry.Api.Services;

/// <summary>Observes the existing provider path; never stores prompts, response prose or credentials.</summary>
public sealed class ModelCallTracker(MemoryDatabase database, TimeProvider clock, IConfiguration configuration)
{
    private readonly AsyncLocal<Invocation?> _current = new();
    private readonly ConcurrentDictionary<string, ActiveCall> _active = new();
    public sealed class Invocation(ApiCallIdentity identity, Action release) : IDisposable
    {
        public ApiCallIdentity Identity { get; } = identity;
        public string? CallId { get; internal set; }
        public void Dispose() => release();
    }
    private sealed record ActiveCall(string ModelId, string Purpose, CancellationTokenSource Stop);
    public Invocation Begin(ApiCallIdentity identity)
    {
        RequireKnownPurpose(identity.Purpose);
        var previous = _current.Value;
        var scope = new Invocation(identity, () => _current.Value = previous);
        _current.Value = scope; return scope;
    }
    public IChatModel Wrap(IChatModel model) => model.Profile.Provider == "local-llama" ? model : new TrackedChat(model, this);
    private static bool IsProactiveBackground(string purpose) =>
        ApiCallPurposes.IsBackground(purpose) && purpose != ApiCallPurposes.BackgroundEmbedding;

    public async Task CancelBackgroundAsync(string modelId)
    {
        foreach (var call in _active.Values.Where(x => x.ModelId == modelId && IsProactiveBackground(x.Purpose)))
        {
            try { await call.Stop.CancelAsync(); }
            catch (ObjectDisposedException) { /* The enumerated call has already finished and disposed its token. */ }
        }
    }
    private async Task<(string Id, CancellationTokenSource Stop)> StartAsync(ModelProfile profile, ApiCallIdentity identity, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireKnownPurpose(identity.Purpose);
        var id = Guid.NewGuid().ToString("N");
        var overallLimit = configuration.GetValue<int>("Pry:AcceptanceApiCallLimit");
        if (overallLimit < 0) throw new InvalidOperationException("Invalid acceptance call limit.");
        var revision = await database.TryBeginApiCallAsync(id, profile.Id, profile.ModelName, identity, clock.GetUtcNow(), overallLimit, token);
        if (revision is null)
        {
            var policy = await database.GetApiCallPolicyAsync(profile.Id, token);
            var code = await database.HasReachedApiAcceptanceLimitAsync(overallLimit, token) ? "api_acceptance_limit"
                : IsProactiveBackground(identity.Purpose)
                ? policy.AllowBackgroundCalls ? "api_background_limit" : "api_background_disabled" : "api_acceptance_limit";
            throw new ModelProviderException(code, "本次API调用未获得许可或已达到调用上限。", false);
        }
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _active[id] = new(profile.Id, identity.Purpose, stop);
        if (_current.Value is { } current && identity.Purpose != ApiCallPurposes.BackgroundEmbedding) current.CallId = id;
        // A policy change after the SQL reservation must still cancel before sending.
        try
        {
            if (IsProactiveBackground(identity.Purpose))
            {
                var policy = await database.GetApiCallPolicyAsync(profile.Id, token);
                if (!policy.AllowBackgroundCalls || policy.Revision != revision)
                    throw new ModelProviderException("api_call_permission_changed", "后台API调用许可已经改变。", false);
            }
            stop.Token.ThrowIfCancellationRequested();
            return (id, stop);
        }
        catch (Exception error)
        {
            _active.TryRemove(id, out _); stop.Dispose();
            await database.FinishApiCallAsync(id, error is OperationCanceledException ? "cancelled" : "failed",
                error is ModelProviderException provider ? provider.Code : "call_start_failed", null, clock.GetUtcNow(), CancellationToken.None);
            throw;
        }
    }
    private async Task EndAsync(string id, string outcome, string? code, ChatUsageReport? usage)
    {
        _active.TryRemove(id, out _);
        await database.FinishApiCallAsync(id, outcome, code, usage, clock.GetUtcNow(), CancellationToken.None);
    }
    private static void RequireKnownPurpose(string? purpose)
    {
        if (!ApiCallPurposes.IsKnown(purpose))
            throw new ModelProviderException("api_call_purpose_unknown", "API调用用途未获支持。", false);
    }
    private sealed class TrackedChat(IChatModel inner, ModelCallTracker owner) : IChatModel
    {
        public ModelProfile Profile => inner.Profile;
        public async IAsyncEnumerable<string> StreamAsync(string systemPrompt, IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<string>? imagePaths, ChatRequestOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var identity = owner._current.Value?.Identity ?? new ApiCallIdentity("", messages.LastOrDefault()?.ConversationId ?? "", ApiCallPurposes.ForegroundOther, 0, 0);
            var call = await owner.StartAsync(Profile, identity, cancellationToken);
            using var stop = call.Stop;
            ChatUsageReport? usage = null; var outcome = "failed"; string? code = null;
            var previous = options?.UsageObserver;
            var actualOptions = (options ?? new()) with { UsageObserver = report => { usage = report; previous?.Invoke(report); } };
            try
            {
                await using var stream = inner.StreamAsync(systemPrompt, messages, imagePaths, actualOptions, stop.Token).GetAsyncEnumerator(stop.Token);
                while (true)
                {
                    bool next;
                    try { next = await stream.MoveNextAsync(); }
                    catch (OperationCanceledException) { outcome = "cancelled"; code = "cancelled_usage_may_be_unknown"; throw; }
                    catch (ModelProviderException ex) { code = ex.Code; throw; }
                    catch { code = "provider_failure"; throw; }
                    if (!next) { outcome = "response_completed"; break; }
                    yield return stream.Current;
                }
            }
            finally { await owner.EndAsync(call.Id, outcome, code, usage); }
        }
    }

    public IEmbeddingProvider WrapEmbedding(IEmbeddingProvider provider, ModelProfile profile,
        AsyncLocal<Action<ChatUsageReport>?> observer) => new TrackedEmbedding(provider, profile, observer, this);
    private sealed class TrackedEmbedding(IEmbeddingProvider inner, ModelProfile profile,
        AsyncLocal<Action<ChatUsageReport>?> observer, ModelCallTracker owner) : IEmbeddingProvider
    {
        public string ModelId => inner.ModelId;
        public int Dimensions => inner.Dimensions;
        public async Task<float[]> EncodeAsync(string text, CancellationToken cancellationToken = default)
        {
            var current = owner._current.Value?.Identity;
            var identity = new ApiCallIdentity(current?.CharacterId ?? "", current?.ConversationId ?? "", ApiCallPurposes.BackgroundEmbedding, current?.TurnId ?? 0, current?.GenerationId ?? 0);
            var call = await owner.StartAsync(profile, identity, cancellationToken); using var stop = call.Stop;
            ChatUsageReport? usage = null; var previous = observer.Value;
            observer.Value = report => usage = report;
            var outcome = "failed"; string? code = null;
            try { var vector = await inner.EncodeAsync(text, stop.Token); outcome = "response_completed"; return vector; }
            catch (OperationCanceledException) { outcome = "cancelled"; code = "cancelled_usage_may_be_unknown"; throw; }
            catch (ModelProviderException ex) { code = ex.Code; throw; }
            finally { observer.Value = previous; await owner.EndAsync(call.Id, outcome, code, usage); }
        }
    }
}
