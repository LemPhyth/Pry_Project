using System.Text.RegularExpressions;

namespace Pry.Core.Memory;

public sealed class MemoryQueryService(IMemoryRepository repository, IMemorySemanticSignal? semantic = null,
    ITokenEstimator? estimator = null) : IMemoryQuery
{
    private readonly ITokenEstimator _tokens = estimator ?? new ConservativeTokenEstimator();

    /// <summary>Uses the same bounded, whole-question grammar as own-fact retrieval; no hit is required.</summary>
    public static bool IsExplicitOwnFactRecall(string? question) => question is not null && OwnFactRecall.Parse(question) is not null;

    public async Task<MemoryContext> RetrieveAsync(MemoryQuery query, CancellationToken token = default)
    {
        query.Scope.Validate(); token.ThrowIfCancellationRequested();
        MemoryContext Result(MemoryQueryOutcome outcome, IReadOnlyList<MemoryHit> hits, int considered,
            int relevant, long revision, bool available, params string[] reasons) =>
            new(query.Scope, outcome, hits, new(considered, relevant, hits.Count, revision, available, reasons));
        if (query.BudgetTokens < 1 || query.MaxMemories < 1 || query.Query.Length > 20000)
            return Result(MemoryQueryOutcome.Rejected, [], 0, 0, 0, false, "invalid_budget_or_query");
        try
        {
            var revision = await repository.RevisionAsync(query.Scope, token);
            var candidates = repository is IBoundedMemoryRepository bounded
                ? await bounded.QueryCandidatesAsync(query, 128, token)
                : await repository.ListAsync(query.Scope, token); // Existing in-memory prototypes only.
            var current = candidates
                .Where(x => x.Status == "active" && x.Confidence >= .5 && x.ScopeKey == query.Scope.Key &&
                    x.Record.CharacterId == query.Scope.CharacterId).ToArray();
            IReadOnlyDictionary<long, double> similarities = new Dictionary<long, double>();
            var available = false;
            if (semantic is not null)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    similarities = await semantic.ScoreAsync(query.Scope, query.Query, current, timeout.Token).WaitAsync(timeout.Token);
                    available = true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { /* Report degraded outcome even if the result is empty. */ }
            }
            var terms = Terms(query.Query); var now = query.Now ?? DateTimeOffset.UtcNow;
            var recall = OwnFactRecall.Parse(query.Query);
            var ranked = new List<MemoryHit>();
            foreach (var item in current)
            {
                // An explicit self-recall question names a fact category, not its unknown answer.
                // Keep that signal within its category and polarity even when lexical/semantic
                // overlap would otherwise admit another kind of assertion.
                if (recall is not null && !recall.Matches(item)) continue;
                var keyword = KeywordScore(terms, item.Record.Summary, item.Record.Tags);
                if (recall is not null) keyword = 1;
                var sim = similarities.GetValueOrDefault(item.Record.Id);
                if (!double.IsFinite(sim)) sim = 0;
                sim = Math.Clamp(sim, 0, 1);
                // Relevance eligibility precedes all popularity/recency/relationship boosts.
                if (keyword < .25 && (!available || sim < .65)) continue;
                var age = Math.Max(0, (now - (item.Record.UpdatedAt ?? item.Record.CreatedAt)).TotalDays);
                var halfLife = item.Record.Kind == "event" ? 14 : item.Record.Kind == "preference" ? 365 : 90;
                var recency = Math.Pow(.5, age / halfLife);
                var conversation = item.Evidence.Any(x => x.ConversationId == query.ConversationId) ? 1 : 0;
                var relationship = query.RelationshipRelevance?.GetValueOrDefault(item.Record.Id) ?? 0;
                if (!double.IsFinite(relationship)) relationship = 0;
                var score = .35 * Math.Max(keyword, sim) + .20 * keyword + .10 * recency +
                    .15 * item.Record.Importance + .10 * conversation + .05 * Math.Clamp(relationship, 0, 1) + .05 * item.Confidence;
                if (score < .35) continue;
                List<string> signals = [$"keyword:{keyword:F2}", $"semantic:{sim:F2}", $"recency:{recency:F2}",
                    $"importance:{item.Record.Importance:F2}", $"conversation:{conversation}", $"relationship:{relationship:F2}"];
                if (recall is not null) signals.Add($"own_fact:{recall.Kind}:{recall.Category}");
                ranked.Add(new(item, score, signals));
            }
            var selected = new List<MemoryHit>(); var topics = new HashSet<string>(); var remaining = query.BudgetTokens;
            foreach (var hit in ranked.OrderByDescending(x => x.Score).ThenByDescending(x => x.Memory.Record.Id))
            {
                if (selected.Count >= Math.Min(6, query.MaxMemories)) break;
                var topic = hit.Memory.TopicKey.Length == 0 ? $"id:{hit.Memory.Record.Id}" : hit.Memory.TopicKey;
                // Whole facts only: truncation can remove a negation or a qualifying clause.
                var cost = _tokens.Count(hit.Memory.Record.Summary) + 8;
                if (cost > remaining || !topics.Add(topic)) continue;
                selected.Add(hit); remaining -= cost;
            }
            var latestRevision = await repository.RevisionAsync(query.Scope, token);
            if (revision != latestRevision && selected.Count > 0)
            {
                var ids = selected.Select(x => x.Memory.Record.Id).ToArray();
                var reloaded = repository is IBoundedMemoryRepository boundedRepo
                    ? await boundedRepo.GetByIdsAsync(query.Scope, ids, token)
                    : await repository.ListAsync(query.Scope, token);
                var verified = reloaded
                    .Where(x => x.ScopeKey == query.Scope.Key && x.Record.CharacterId == query.Scope.CharacterId
                        && x.Status == "active" && x.Confidence >= .5)
                    .ToDictionary(x => x.Record.Id);
                selected = selected.Where(hit => verified.TryGetValue(hit.Memory.Record.Id, out var fresh)
                    && fresh.Revision == hit.Memory.Revision && fresh.Record.Summary == hit.Memory.Record.Summary).ToList();
                revision = latestRevision;
            }
            var outcome = semantic is not null && !available ? MemoryQueryOutcome.DegradedKeywordOnly
                : selected.Count == 0 ? MemoryQueryOutcome.Empty : MemoryQueryOutcome.Ok;
            return Result(outcome, selected, current.Length, ranked.Count, revision, available,
                semantic is null ? "keyword_only_configured" : available ? "hybrid" : "semantic_unavailable");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return Result(MemoryQueryOutcome.Unavailable, [], 0, 0, 0, false, "repository_unavailable");
        }
    }

    internal sealed record OwnFactRecall(string Kind, string Prefix, string Topic, string Category,
        bool BothPreferencePolarities = false)
    {
        private const string Start = @"\A(?:你(?:还)?记得|还记得|请(?:你)?告诉我|告诉我|请问)?";
        private const string End = @"(?:吗|呢|来着)?[？?]?\z";
        private static readonly Regex Preference = new(Start +
            @"我(?:现在)?(?<verb>不喜欢|喜欢)(?:什么|哪(?:一)?种|哪些|哪(?:一)?款)(?<category>[\u3400-\u9fff]{0,8}?)" + End,
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        private static readonly Regex CombinedPreference = new(Start +
            @"我(?:现在)?喜欢(?:和|与|、)不喜欢(?:什么|哪(?:一)?种|哪些|哪(?:一)?款)(?<category>[\u3400-\u9fff]{0,8}?)" + End,
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        private static readonly Regex Residence = new(Start + @"我(?:现在)?住(?:在)?(?:哪里|哪儿|什么地方)" + End,
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        private static readonly Regex Name = new(Start + @"我(?:叫什么(?:名字)?|的名字是什么)" + End,
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        private static readonly Regex SimpleValue = new(@"\A[\p{L}0-9 ·-]{1,40}\z",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

        public static OwnFactRecall? Parse(string question)
        {
            // Whole-sentence grammar deliberately excludes quotations, hypothetical clauses,
            // denials, other subjects and appended instructions; it is not an intent model.
            if (question.Length > 100 || question.IndexOfAny(['\r', '\n']) >= 0) return null;
            var text = question.Trim();
            var combined = CombinedPreference.Match(text);
            if (combined.Success)
                return new("preference", "用户喜欢", "preference:", combined.Groups["category"].Value,
                    BothPreferencePolarities: true);
            var match = Preference.Match(text);
            if (match.Success)
                return new("preference", "用户" + match.Groups["verb"].Value, "preference:", match.Groups["category"].Value);
            if (Residence.IsMatch(text)) return new("personal_context", "用户住在", "personal:residence", "residence");
            if (Name.IsMatch(text)) return new("personal_context", "用户叫", "personal:name", "name");
            return null;
        }

        public bool Matches(MemoryEntry memory) =>
            Matches(memory.Record.Kind, memory.Record.Summary, memory.Record.Tags, memory.TopicKey);

        public bool Matches(string kind, string content, string tags, string topicKey)
        {
            if (kind != Kind ||
                (topicKey.Length != 0 && !(Kind == "preference"
                    ? topicKey.StartsWith(Topic, StringComparison.Ordinal) : topicKey == Topic))) return false;
            var summary = content.Trim().TrimEnd('。', '.', '！', '!');
            var prefix = BothPreferencePolarities && summary.StartsWith("用户不喜欢", StringComparison.Ordinal)
                ? "用户不喜欢" : Prefix;
            if (!summary.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var value = summary[prefix.Length..];
            if (!SimpleValue.IsMatch(value) || value.IndexOfAny(['我', '你', '他', '她', '它', '但', '没', '不']) >= 0) return false;
            // A literal category suffix (e.g. 茶/咖啡) or a standalone category tag is a
            // bounded clue. No answer dictionary, category inference or all-memory fallback.
            return Kind != "preference" || Category.Length == 0 || value.EndsWith(Category, StringComparison.Ordinal) ||
                Regex.Split(tags, @"[\s,，;；|]+").Contains(Category, StringComparer.Ordinal);
        }
    }

    private static readonly HashSet<string> Stop = ["用户", "喜欢", "现在", "今天", "一下", "什么", "可以", "我们", "你们", "我想", "聊聊", "the", "is", "a", "i", "you", "like"];
    private static double KeywordOverlap(HashSet<string> query, HashSet<string> words) =>
        query.Count == 0 || words.Count == 0 ? 0 : (double)query.Intersect(words).Count() / Math.Min(query.Count, words.Count);

    internal static double KeywordScore(HashSet<string> terms, string summary, string tags)
    {
        var words = Terms(summary);
        var bodyKeyword = KeywordOverlap(terms, words);
        words.UnionWith(Terms(tags));
        // Unrelated metadata can add clues but cannot dilute the assertion's score.
        return Math.Max(bodyKeyword, KeywordOverlap(terms, words));
    }

    internal static HashSet<string> Terms(string value)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(value.ToLowerInvariant(), @"[a-z0-9]+|[\u3400-\u9fff]+"))
        {
            var word = match.Value;
            if (word[0] <= 127) { if (word.Length >= 2 && !Stop.Contains(word)) result.Add(word); }
            else for (var i = 0; i < word.Length - 1; i++)
            {
                var pair = word.Substring(i, 2);
                if (!Stop.Contains(pair)) result.Add(pair);
            }
        }
        return result;
    }
}
