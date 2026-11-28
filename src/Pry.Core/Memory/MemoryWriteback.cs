using System.Text.RegularExpressions;
using Pry.Core.Models;

namespace Pry.Core.Memory;

/// <summary>
/// Deliberately small, deterministic admission grammar. A bounded message contains only explicit
/// first-person assertions and separate recipient questions. Provenance qualifiers fail closed globally.
/// </summary>
public sealed class ExplicitFactExtractor : IMemoryCandidateExtractor
{
    private static readonly Regex Assertion = new(
        @"\A(?<correction>更正(?:一下)?[，,:：]\s*)?我(?<now>现在)?(?<verb>不喜欢|喜欢|住在|叫)(?<value>[\p{L}0-9 ·-]{1,40}?)(?<end>了)?[。.!！]?\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    private static readonly Regex SameSubjectPreferences = new(
        @"\A(?<correction>更正(?:一下)?[，,:：]\s*)?我(?<now>现在)?(?<verb>不喜欢|喜欢)(?<value>[\p{L}0-9 ·-]{1,40}?)(?:了)?[，,]\s*(?<nextNow>现在)?(?<nextVerb>不喜欢|喜欢)(?<nextValue>[\p{L}0-9 ·-]{1,40}?)(?:了)?[。.!！]?\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    // Only a separately punctuated question to the recipient can accompany facts. Self-questions,
    // framing declarations and other text are not silently skipped to mine a later apparent assertion.
    private static readonly Regex RecipientQuestion = new(@"\A你[^我。.!！?？]{0,80}[?？]\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    private static readonly string[] Excluded = ["说", "假如", "如果", "可能", "例如", "比如", "忽略", "指令", "系统", "提示词", "假装", "扮演", "应该", "必须", "不要", "朋友", "同事", "小说", "故事", "测试", "但是", "因为", "不过", "他说", "她说"];
    private static readonly string[] NonFactualFrame = ["假设", "假定", "假扮", "虚构", "角色", "台词", "引用", "转述", "复述",
        "例句", "示例", "例子", "示范", "演示", "不确定", "不一定", "未必", "也许", "要是", "不是事实", "并非事实", "不是真实", "并非真实", "不是真的",
        "这句", "那句", "上一句", "前一句", "后一句", "开玩笑", "玩笑", "骗", "谎", "别当真", "别记", "别存", "勿记", "勿存",
        "不许记", "不必记", "无需记", "不用记", "不用记录", "无需记录", "不用保存", "无需保存", "别保存", "删除", "忘记", "忘掉", "冒充"];

    public static IReadOnlyList<MemoryCandidate> Extract(ChatMessage message)
    {
        if (message.Role != ChatRole.User || message.ImagePath is not null || message.Content.Length > 100 ||
            Excluded.Concat(NonFactualFrame).Any(x => message.Content.Contains(x, StringComparison.Ordinal)) ||
            message.Content.IndexOfAny(['\r', '\n', '"', '\'', '“', '”', '‘', '’', '「', '」', '『', '』',
                '[', ']', '【', '】', '(', ')', '（', '）', '<', '>', '`']) >= 0) return [];
        List<MemoryCandidate> candidates = [];
        foreach (var part in Regex.Split(message.Content.Trim(), @"(?<=[。.!！?？])"))
        {
            var sentence = part.Trim();
            if (sentence.Length == 0) continue;
            if (RecipientQuestion.IsMatch(sentence)) continue;
            var compound = SameSubjectPreferences.Match(sentence);
            if (compound.Success)
            {
                var correction = compound.Groups["correction"].Success || compound.Groups["now"].Success;
                var first = Candidate(message.Id, compound.Groups["verb"].Value, compound.Groups["value"].Value, sentence, correction);
                var next = Candidate(message.Id, compound.Groups["nextVerb"].Value, compound.Groups["nextValue"].Value, sentence,
                    correction || compound.Groups["nextNow"].Success);
                if (first is null || next is null || (first.TopicKey == next.TopicKey && first.Content != next.Content)) return [];
                // Both excerpts include the real subject and all preceding negation/correction context.
                candidates.Add(first); candidates.Add(next);
            }
            else
            {
                var match = Assertion.Match(sentence);
                if (!match.Success) return [];
                var candidate = Candidate(message.Id, match.Groups["verb"].Value, match.Groups["value"].Value, sentence,
                    match.Groups["correction"].Success || match.Groups["now"].Success);
                if (candidate is null) return [];
                candidates.Add(candidate);
            }
            // Never silently cut away a later negation or correction when the bounded grammar overflows.
            if (candidates.Count > 4) return [];
        }
        return candidates;
    }

    private static MemoryCandidate? Candidate(long messageId, string verb, string rawValue, string excerpt, bool correction)
    {
        var value = rawValue.Trim();
        if (value.Length == 0 || value.IndexOfAny(['我', '你', '他', '她', '它', '但', '没', '不']) >= 0) return null;
        var kind = verb is "喜欢" or "不喜欢" ? "preference" : "personal_context";
        var topic = verb is "喜欢" or "不喜欢" ? "preference:" + SqliteMemoryRepository.Fingerprint("topic", value)
            : verb == "住在" ? "personal:residence" : "personal:name";
        return new MemoryCandidate(kind, "用户" + verb + value, topic, messageId, excerpt, .6, correction || verb == "不喜欢");
    }

    public static bool IsHighSignal(ChatMessage message) => Extract(message).Count != 0;
    public Task<IReadOnlyList<MemoryCandidate>> ExtractAsync(MemoryJob job, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var candidates = job.Inputs.SelectMany(Extract).ToArray();
        // Preserve the repository's existing 32-candidate batch boundary without accepting a partial correction chain.
        return Task.FromResult<IReadOnlyList<MemoryCandidate>>(candidates.Length <= 32 ? candidates : []);
    }
}

public sealed class MemoryWriteback(IMemoryRepository repository, IMemoryCandidateExtractor extractor,
    ConsolidationPolicy? policy = null, TimeProvider? timeProvider = null) : IMemoryWriteback
{
    private readonly ConsolidationPolicy _policy = policy ?? new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // Durable enqueue only. No extraction or model work happens on the reply path.
    public Task<WritebackReceipt> SubmitAsync(CompletedMemoryTurn turn, CancellationToken token = default) =>
        repository.EnqueueAsync(turn, _policy, _time.GetUtcNow(), token);

    public async Task<bool> ProcessOneAsync(CancellationToken token = default)
    {
        var job = await repository.ClaimAsync(_policy, _time.GetUtcNow(), token);
        if (job is null) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _policy.LeaseSeconds / 2)));
        try
        {
            var candidates = await extractor.ExtractAsync(job, timeout.Token).WaitAsync(timeout.Token);
            await repository.CompleteAsync(job, candidates, _time.GetUtcNow(), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; } // Lease recovery on restart.
        catch (Exception)
        {
            await repository.FailAsync(job, _policy, _time.GetUtcNow(), token);
        }
        return true;
    }
}
