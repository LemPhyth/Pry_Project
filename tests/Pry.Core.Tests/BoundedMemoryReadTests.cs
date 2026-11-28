using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Core.Tests;

public sealed class BoundedMemoryReadTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-bounded-memory-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_root, "memory.db");
    private readonly MemoryScope _scope = new("instance:bounded", "pry");
    private MemoryDatabase _db = null!;
    private SqliteMemoryRepository Repo => _db.LongTerm;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = new(DatabasePath); await _db.InitializeAsync(Token);
        await _db.EnsureConversationAsync("source", _scope.CharacterId, Token);
        await Repo.BindConversationAsync(_scope, "source", Token);
    }

    public ValueTask DisposeAsync()
    {
        SqliteTestPools.Clear(DatabasePath); Directory.Delete(_root, true); return ValueTask.CompletedTask;
    }

    private Task<MemoryEntry> Save(string kind, string summary, string tags = "", double importance = .8,
        MemoryScope? scope = null) => Repo.SaveManualAsync(scope ?? _scope, kind, summary, tags, importance, token: Token);
    private MemoryQuery Query(string text, int budget = 480) => new(_scope, "new-room", text, BudgetTokens: budget);

    // Synthetic direct SQL creates scale/invalid metadata states without thousands of unrelated writeback turns.
    private async Task Seed(int count, string summary = "无关的合成资料", string kind = "event", string tags = "",
        string status = "active", double confidence = 1, MemoryScope? scope = null, string? topic = null)
    {
        await using var c = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = DatabasePath, ForeignKeys = true, Pooling = false }.ToString());
        await c.OpenAsync(Token); using var tx = c.BeginTransaction();
        await using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<$count)
            INSERT INTO memories(character_id,kind,summary,tags,importance,created_at,updated_at,scope_key,status,confidence,topic_key)
            SELECT $c,$kind,$summary||n,$tags,1,$now,$now,$s,$status,$confidence,COALESCE($topic,'') FROM numbers
            """;
        cmd.Parameters.AddWithValue("$count", count); cmd.Parameters.AddWithValue("$c", (scope ?? _scope).CharacterId);
        cmd.Parameters.AddWithValue("$s", (scope ?? _scope).Key); cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$summary", summary); cmd.Parameters.AddWithValue("$tags", tags);
        cmd.Parameters.AddWithValue("$status", status); cmd.Parameters.AddWithValue("$confidence", confidence);
        cmd.Parameters.AddWithValue("$topic", (object?)topic ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(Token); await tx.CommitAsync(Token);
    }

    private async Task Run(string sql, params (string Name, object Value)[] args)
    {
        await using var c = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = DatabasePath, ForeignKeys = true, Pooling = false }.ToString());
        await c.OpenAsync(Token); await using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync(Token);
    }

    [Fact]
    public async Task Thousands_of_newer_unrelated_rows_do_not_hide_an_old_relevant_fact_or_hydrate_the_scope()
    {
        var old = await Save("event", "用户曾在青海湖完成骑行", importance: .6);
        await Run("UPDATE memories SET created_at='2020-01-01T00:00:00+00:00',updated_at=NULL WHERE id=$id", ("$id", old.Record.Id));
        await Seed(3000);
        var spy = new BoundedSpy(Repo); var signal = new CapturingSignal(fail: true);
        var context = await new MemoryQueryService(spy, signal).RetrieveAsync(Query("青海湖骑行"), Token);
        Assert.Equal(MemoryQueryOutcome.DegradedKeywordOnly, context.Outcome);
        Assert.Equal(old.Record.Id, Assert.Single(context.Hits).Memory.Record.Id);
        Assert.Equal(128, spy.RequestedLimit); Assert.Equal(128, context.Trace.Considered);
        Assert.Equal(128, signal.Considered); Assert.Equal(0, spy.ListCalls);
    }

    [Theory]
    [InlineData("你还记得我喜欢什么茶吗？", "用户喜欢红茶")]
    [InlineData("我不喜欢哪种茶？", "用户不喜欢绿茶")]
    [InlineData("我喜欢哪种水果？", "用户喜欢苹果")]
    [InlineData("我住哪里？", "用户住在杭州")]
    [InlineData("我叫什么？", "用户叫小明")]
    public async Task Own_fact_category_and_polarity_are_applied_before_the_candidate_limit(string question, string expected)
    {
        var kind = expected.Contains("喜欢", StringComparison.Ordinal) ? "preference" : "personal_context";
        var old = await Save(kind, expected, expected.EndsWith("苹果", StringComparison.Ordinal) ? "水果,manual-kept" : "");
        await Seed(240, "用户喜欢合成乐器", "preference", "茶具");
        await Seed(240, "用户不喜欢合成乐器", "preference", "茶具");
        await Seed(240, "用户说角色喜欢红茶", "preference", "茶");
        var context = await new MemoryQueryService(Repo).RetrieveAsync(Query(question), Token);
        Assert.Equal(old.Record.Id, Assert.Single(context.Hits).Memory.Record.Id);
        Assert.Equal(1, context.Trace.Considered);
        Assert.Contains(context.Hits[0].Signals, x => x.StartsWith("own_fact:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Eligible_scope_filter_precedes_limit_and_ID_revalidation_returns_current_status_without_scope_leaks()
    {
        var valid = await Save("preference", "用户喜欢红茶");
        await Run("UPDATE memories SET confidence=.5 WHERE id=$id", ("$id", valid.Record.Id));
        await Seed(150, "用户喜欢白茶", "preference", "茶", confidence: .49);
        await Seed(150, "用户喜欢绿茶", "preference", "茶", status: "superseded");
        await Seed(150, "用户喜欢黑茶", "preference", "茶", scope: new("instance:other", "pry"));
        await Seed(150, "用户喜欢花茶", "preference", "茶", scope: new(_scope.Key, "other-character"));
        var candidates = await Repo.QueryCandidatesAsync(Query("我喜欢什么茶？"), 128, Token);
        Assert.Equal(valid.Record.Id, Assert.Single(candidates).Record.Id);
        var page = await Repo.ListPageAsync(_scope, 0, 100, token: Token);
        var inactive = Assert.Single(page.Items.Where(x => x.Confidence < .5).Take(1));
        await Run("UPDATE memories SET status='orphaned',state_version=state_version+1 WHERE id=$id", ("$id", valid.Record.Id));
        var rechecked = await Repo.GetByIdsAsync(_scope, [valid.Record.Id, inactive.Record.Id, valid.Record.Id, long.MaxValue], Token);
        Assert.Equal(2, rechecked.Count);
        Assert.Equal("orphaned", rechecked.Single(x => x.Record.Id == valid.Record.Id).Status);
        Assert.Equal(valid.Revision + 1, rechecked.Single(x => x.Record.Id == valid.Record.Id).Revision);
        Assert.Empty(await Repo.QueryCandidatesAsync(Query("我喜欢什么茶？"), 128, Token));
        Assert.All(rechecked, x => { Assert.Equal(_scope.Key, x.ScopeKey); Assert.Equal("pry", x.Record.CharacterId); });
    }

    [Fact]
    public async Task Pagination_is_stable_bounded_and_reports_a_cursor_only_when_another_row_exists()
    {
        await Seed(201); await Seed(20, scope: new("instance:private", "pry"));
        var first = await Repo.ListPageAsync(_scope, 0, 100, token: Token);
        Assert.Equal(100, first.Items.Count); Assert.Equal(first.Items[^1].Record.Id, first.NextCursor);
        var second = await Repo.ListPageAsync(_scope, first.NextCursor!.Value, 100, token: Token);
        Assert.Equal(100, second.Items.Count); Assert.Equal(second.Items[^1].Record.Id, second.NextCursor);
        var third = await Repo.ListPageAsync(_scope, second.NextCursor!.Value, 100, token: Token);
        Assert.Single(third.Items); Assert.Null(third.NextCursor);
        Assert.Equal(201, first.Items.Concat(second.Items).Concat(third.Items).Select(x => x.Record.Id).Distinct().Count());
        var empty = await Repo.ListPageAsync(_scope, third.Items[0].Record.Id, 100, token: Token);
        Assert.Empty(empty.Items); Assert.Null(empty.NextCursor);
    }

    [Fact]
    public async Task Management_search_includes_inactive_metadata_and_treats_SQL_wildcards_as_literal_text()
    {
        var fact = await Save("preference", "用户喜欢红茶", "manual-kept,archive-key");
        await Save("event", "100% 的合成描述");
        await Save("event", "无关的合成记录");
        await Run("UPDATE memories SET status='orphaned' WHERE id=$id", ("$id", fact.Record.Id));
        Assert.Equal(fact.Record.Id, Assert.Single((await Repo.ListPageAsync(_scope, 0, 100, "archive-key", Token)).Items).Record.Id);
        Assert.Equal(fact.Record.Id, Assert.Single((await Repo.ListPageAsync(_scope, 0, 100, "ORPHANED", Token)).Items).Record.Id);
        Assert.Single((await Repo.ListPageAsync(_scope, 0, 100, "%", Token)).Items);
        Assert.Empty((await Repo.ListPageAsync(_scope, 0, 100, "' OR 1=1 --", Token)).Items);
    }

    [Fact]
    public async Task Exact_ID_reads_and_selected_candidate_evidence_preserve_source_provenance_after_restart()
    {
        var input = await _db.AddMessageAsync("source", ChatRole.User, "我喜欢红茶", null, Token);
        var output = await _db.AddMessageAsync("source", ChatRole.Assistant, "收到。", null, Token);
        var policy = new ConsolidationPolicy(DelaySeconds: 0);
        var now = DateTimeOffset.UtcNow;
        Assert.True((await Repo.EnqueueAsync(new(_scope, "source", "source-turn", [input], [output]), policy, now, Token)).Accepted);
        var job = Assert.IsType<MemoryJob>(await Repo.ClaimAsync(policy, now, Token));
        Assert.True(await Repo.CompleteAsync(job, await new ExplicitFactExtractor().ExtractAsync(job, Token), now, Token));
        await Seed(300);
        var repo = new SqliteMemoryRepository(DatabasePath);
        var candidate = Assert.Single(await repo.QueryCandidatesAsync(Query("我喜欢什么茶？"), 128, Token));
        var evidence = Assert.Single(candidate.Evidence);
        Assert.Equal(input, evidence.MessageId); Assert.Equal("source", evidence.ConversationId); Assert.Equal("我喜欢红茶", evidence.Excerpt);
        var exact = Assert.Single(await repo.GetByIdsAsync(_scope, [candidate.Record.Id], Token));
        Assert.Equal(candidate.Evidence, exact.Evidence);
        Assert.Empty(await repo.GetByIdsAsync(new("instance:private", "pry"), [candidate.Record.Id], Token));
        await Repo.DeleteAsync(_scope, candidate.Record.Id, Token);
        Assert.Empty(await repo.GetByIdsAsync(_scope, [candidate.Record.Id], Token));
    }

    [Fact]
    public async Task Topic_dedup_and_whole_fact_budget_remain_in_force_after_bounded_selection()
    {
        var old = await Save("preference", "用户喜欢红茶");
        var current = await Save("preference", "用户喜欢白茶");
        await Run("UPDATE memories SET topic_key='preference:tea' WHERE id IN ($old,$current)",
            ("$old", old.Record.Id), ("$current", current.Record.Id));
        await Seed(300);
        var result = await new MemoryQueryService(Repo).RetrieveAsync(Query("我喜欢什么茶？"), Token);
        Assert.Equal(current.Record.Id, Assert.Single(result.Hits).Memory.Record.Id);
        Assert.Empty((await new MemoryQueryService(Repo).RetrieveAsync(Query("我喜欢什么茶？", 1), Token)).Hits);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(129)]
    public async Task Invalid_candidate_limits_are_rejected(int limit) =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Repo.QueryCandidatesAsync(Query("红茶"), limit, Token));

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(0, 0)]
    [InlineData(0, 101)]
    public async Task Invalid_page_bounds_are_rejected(long after, int limit) =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Repo.ListPageAsync(_scope, after, limit, token: Token));

    private sealed class CapturingSignal(bool fail) : IMemorySemanticSignal
    {
        public int Considered { get; private set; }
        public Task<IReadOnlyDictionary<long, double>> ScoreAsync(MemoryScope scope, string query,
            IReadOnlyList<MemoryEntry> current, CancellationToken token = default)
        {
            Considered = current.Count;
            if (fail) throw new IOException("Synthetic embedding outage.");
            return Task.FromResult<IReadOnlyDictionary<long, double>>(new Dictionary<long, double>());
        }
    }

    private sealed class BoundedSpy(SqliteMemoryRepository inner) : IMemoryRepository, IBoundedMemoryRepository
    {
        public int ListCalls { get; private set; }
        public int RequestedLimit { get; private set; }
        public Task<IReadOnlyList<MemoryEntry>> ListAsync(MemoryScope scope, CancellationToken token = default)
        { ListCalls++; throw new InvalidOperationException("Production retrieval must use the bounded port."); }
        public Task<long> RevisionAsync(MemoryScope scope, CancellationToken token = default) => inner.RevisionAsync(scope, token);
        public Task<IReadOnlyList<MemoryEntry>> QueryCandidatesAsync(MemoryQuery query, int limit, CancellationToken token = default)
        { RequestedLimit = limit; return inner.QueryCandidatesAsync(query, limit, token); }
        public Task<IReadOnlyList<MemoryEntry>> GetByIdsAsync(MemoryScope scope, IReadOnlyList<long> ids, CancellationToken token = default) => inner.GetByIdsAsync(scope, ids, token);
        public Task<MemoryEntryPage> ListPageAsync(MemoryScope scope, long afterId, int limit, string? query = null, CancellationToken token = default) => inner.ListPageAsync(scope, afterId, limit, query, token);
        public Task<MemoryEntry> SaveManualAsync(MemoryScope scope, string kind, string content, string tags, double importance, long? id = null, CancellationToken token = default) => throw new NotSupportedException();
        public Task<ConfirmKeepResult> ConfirmKeepAsync(MemoryScope scope, long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task DeleteAsync(MemoryScope scope, long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task ClearAsync(MemoryScope scope, CancellationToken token = default) => throw new NotSupportedException();
        public Task<WritebackReceipt> EnqueueAsync(CompletedMemoryTurn turn, ConsolidationPolicy policy, DateTimeOffset now, CancellationToken token = default) => throw new NotSupportedException();
        public Task<MemoryJob?> ClaimAsync(ConsolidationPolicy policy, DateTimeOffset now, CancellationToken token = default) => throw new NotSupportedException();
        public Task<bool> CompleteAsync(MemoryJob job, IReadOnlyList<MemoryCandidate> candidates, DateTimeOffset now, CancellationToken token = default) => throw new NotSupportedException();
        public Task FailAsync(MemoryJob job, ConsolidationPolicy policy, DateTimeOffset now, CancellationToken token = default) => throw new NotSupportedException();
    }
}
