using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pry.Core.Models;

namespace Pry.Core.Memory;

public sealed partial class SqliteMemoryRepository
{
    private const string EntryColumns = """
        m.id,m.character_id,m.kind,m.summary,m.tags,m.importance,m.source_message_id,m.created_at,
        m.updated_at,m.last_used_at,m.status,m.confidence,m.topic_key,m.origin,m.state_version
        """;

    public async Task<IReadOnlyList<MemoryEntry>> QueryCandidatesAsync(MemoryQuery query, int limit,
        CancellationToken token = default)
    {
        query.Scope.Validate();
        if (limit is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(limit));
        if (query.Query.Length > 20000) throw new ArgumentException("Memory query too long.", nameof(query));
        token.ThrowIfCancellationRequested();
        var terms = MemoryQueryService.Terms(query.Query);
        var recall = MemoryQueryService.OwnFactRecall.Parse(query.Query);
        var now = query.Now ?? DateTimeOffset.UtcNow;
        await using var c = await Open(token);
        // Connection-local functions share the exact Chinese bigram, tag, category and negation rules
        // used by the final scorer. unicode61 FTS cannot provide those Chinese substring semantics.
        // SQL scans the indexed eligible scope to rank it, but only LIMIT rows cross the read boundary.
        c.CreateFunction<string, string, string, string, double>("memory_query_keyword", (kind, summary, tags, topic) =>
            recall is null ? MemoryQueryService.KeywordScore(terms, summary, tags)
                : recall.Matches(kind, summary, tags, topic) ? 1 : -1, isDeterministic: true);
        c.CreateFunction<string, string, double>("memory_query_recency", (kind, date) =>
        {
            var age = Math.Max(0, (now - DateTimeOffset.Parse(date)).TotalDays);
            return Math.Pow(.5, age / (kind == "event" ? 14 : kind == "preference" ? 365 : 90));
        }, isDeterministic: true);
        c.CreateFunction<long, double>("memory_query_relationship", id =>
        {
            var value = query.RelationshipRelevance?.GetValueOrDefault(id) ?? 0;
            return double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        }, isDeterministic: true);
        using var tx = c.BeginTransaction(deferred: true);
        var sql = $$"""
            WITH eligible AS MATERIALIZED (
              SELECT m.id,memory_query_keyword(m.kind,m.summary,m.tags,m.topic_key) AS keyword
              FROM memories m WHERE m.scope_key=$s AND m.character_id=$c AND m.status='active' AND m.confidence>=0.5
            )
            SELECT {{EntryColumns}} FROM memories m JOIN eligible e ON e.id=m.id WHERE e.keyword>=0
            ORDER BY (e.keyword>=0.25) DESC,
              (0.55*e.keyword+0.10*memory_query_recency(m.kind,COALESCE(m.updated_at,m.created_at))+
               0.15*m.importance+0.10*EXISTS(SELECT 1 FROM memory_evidence evidence
                 WHERE evidence.memory_id=m.id AND evidence.conversation_id=$conversation)+
               0.05*memory_query_relationship(m.id)+0.05*m.confidence) DESC,m.id DESC
            LIMIT $limit
            """;
        await using var cmd = Command(c, tx, sql, ("$s", query.Scope.Key), ("$c", query.Scope.CharacterId),
            ("$conversation", query.ConversationId), ("$limit", limit));
        return await ReadEntriesAsync(c, tx, cmd, query.Scope, token);
    }

    public async Task<IReadOnlyList<MemoryEntry>> GetByIdsAsync(MemoryScope scope, IReadOnlyList<long> ids,
        CancellationToken token = default)
    {
        scope.Validate(); token.ThrowIfCancellationRequested();
        if (ids.Count == 0) return [];
        await using var c = await Open(token); using var tx = c.BeginTransaction(deferred: true);
        // One JSON parameter avoids a variable-count SQL/parameter limit, and never interpolates an ID.
        await using var cmd = Command(c, tx, $"""
            SELECT {EntryColumns} FROM memories m WHERE m.scope_key=$s AND m.character_id=$c
              AND m.id IN (SELECT value FROM json_each($ids)) ORDER BY m.id
            """, ("$s", scope.Key), ("$c", scope.CharacterId), ("$ids", JsonSerializer.Serialize(ids.Distinct())));
        return await ReadEntriesAsync(c, tx, cmd, scope, token);
    }

    public async Task<MemoryEntryPage> ListPageAsync(MemoryScope scope, long afterId, int limit,
        string? query = null, CancellationToken token = default)
    {
        scope.Validate();
        if (afterId < 0) throw new ArgumentOutOfRangeException(nameof(afterId));
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        if (query?.Length > 20000) throw new ArgumentException("Memory query too long.", nameof(query));
        token.ThrowIfCancellationRequested();
        var keyword = query?.Trim() ?? "";
        await using var c = await Open(token); using var tx = c.BeginTransaction(deferred: true);
        await using var cmd = Command(c, tx, $"""
            SELECT {EntryColumns} FROM memories m WHERE m.scope_key=$s AND m.character_id=$c AND m.id>$after
              AND ($query='' OR instr(lower(m.summary),lower($query))>0 OR instr(lower(m.tags),lower($query))>0
                OR instr(lower(m.kind),lower($query))>0 OR instr(lower(m.topic_key),lower($query))>0
                OR instr(lower(m.status),lower($query))>0 OR instr(lower(m.origin),lower($query))>0)
            ORDER BY m.id LIMIT $limit
            """, ("$s", scope.Key), ("$c", scope.CharacterId), ("$after", afterId), ("$query", keyword), ("$limit", limit + 1));
        var entries = await ReadEntriesAsync(c, tx, cmd, scope, token, limit);
        return new(entries.Items, entries.HasMore ? entries.Items[^1].Record.Id : null);
    }

    private static async Task<IReadOnlyList<MemoryEntry>> ReadEntriesAsync(SqliteConnection c, SqliteTransaction tx,
        SqliteCommand cmd, MemoryScope scope, CancellationToken token) =>
        (await ReadEntriesAsync(c, tx, cmd, scope, token, int.MaxValue)).Items;

    private static async Task<(IReadOnlyList<MemoryEntry> Items, bool HasMore)> ReadEntriesAsync(
        SqliteConnection c, SqliteTransaction tx, SqliteCommand cmd, MemoryScope scope, CancellationToken token, int limit)
    {
        var result = new List<MemoryEntry>(); var more = false;
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                if (result.Count == limit) { more = true; break; }
                result.Add(new(new MemoryRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetDouble(5), reader.IsDBNull(6) ? null : reader.GetInt64(6),
                    DateTimeOffset.Parse(reader.GetString(7)), reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8)),
                    reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9))), scope.Key,
                    reader.GetString(10), reader.GetDouble(11), reader.GetString(12), reader.GetString(13), reader.GetInt64(14), []));
            }
        if (result.Count == 0) return (result, more);
        var evidence = new Dictionary<long, List<MemoryEvidence>>();
        // Hydrate evidence only for the selected rows, never for every memory in the scope (or the extra cursor row).
        await using (var evidenceCommand = Command(c, tx, """
            SELECT memory_id,message_id,conversation_id,excerpt FROM memory_evidence
            WHERE memory_id IN (SELECT value FROM json_each($ids)) ORDER BY message_id
            """, ("$ids", JsonSerializer.Serialize(result.Select(x => x.Record.Id)))))
        await using (var reader = await evidenceCommand.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                var id = reader.GetInt64(0);
                if (!evidence.TryGetValue(id, out var entries)) evidence[id] = entries = [];
                entries.Add(new(reader.GetInt64(1), reader.GetString(2), reader.GetString(3)));
            }
        return (result.Select(x => x with { Evidence = evidence.GetValueOrDefault(x.Record.Id) ?? [] }).ToArray(), more);
    }
}
