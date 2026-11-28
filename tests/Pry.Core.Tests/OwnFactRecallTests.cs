using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Xunit;

namespace Pry.Core.Tests;

public sealed class OwnFactRecallTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-own-fact-recall-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_root, "memory.db");
    private MemoryDatabase _db = null!;
    private readonly MemoryScope _scope = MemoryScope.ForCharacter("pry");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = new(DatabasePath);
        await _db.InitializeAsync(Token);
    }
    public ValueTask DisposeAsync()
    {
        SqliteTestPools.Clear(DatabasePath);
        Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }
    private Task<MemoryEntry> Save(string kind, string summary, string tags = "", MemoryScope? scope = null) =>
        _db.LongTerm.SaveManualAsync(scope ?? _scope, kind, summary, tags, .8, token: Token);
    private Task<MemoryContext> Query(string text, int budget = 480) => new MemoryQueryService(_db.LongTerm)
        .RetrieveAsync(new(_scope, "new-room", text, BudgetTokens: budget), Token);

    [Theory]
    [InlineData("你记得我现在喜欢和不喜欢什么吗？")]
    [InlineData("我喜欢与不喜欢哪些？")]
    public async Task Explicit_combined_preference_recall_retains_both_polarities_without_other_fact_kinds(string question)
    {
        await Save("preference", "用户喜欢咖啡");
        await Save("preference", "用户不喜欢红茶");
        await Save("personal_context", "用户住在杭州");
        await Save("event", "用户喜欢去过的海边");
        var summaries = (await Query(question)).Hits.Select(x => x.Memory.Record.Summary).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { "用户不喜欢红茶", "用户喜欢咖啡" }.OrderBy(x => x), summaries);
    }

    [Fact]
    public async Task Combined_preference_recall_keeps_the_existing_literal_category_boundary()
    {
        await Save("preference", "用户喜欢红茶");
        await Save("preference", "用户不喜欢绿茶");
        await Save("preference", "用户喜欢咖啡");
        await Save("preference", "用户不喜欢茶杯", "茶具");
        var hits = (await Query("我喜欢和不喜欢什么茶？")).Hits;
        Assert.Equal(2, hits.Count);
        Assert.All(hits, x => Assert.EndsWith("茶", x.Memory.Record.Summary));
        Assert.Empty((await Query("我喜欢和不喜欢什么舞蹈？")).Hits);
    }

    [Theory]
    [InlineData("你还记得我喜欢什么茶吗？", "用户喜欢红茶")]
    [InlineData("我喜欢哪种茶？", "用户喜欢红茶")]
    [InlineData("你记得我喜欢哪一种茶吗？", "用户喜欢红茶")]
    [InlineData("我现在喜欢什么茶呢？", "用户喜欢红茶")]
    [InlineData("我不喜欢什么茶？", "用户不喜欢绿茶")]
    public async Task Explicit_own_tea_recall_returns_the_matching_user_preference_without_instrument_or_opposite_polarity(string question, string expected)
    {
        await Save("preference", "用户喜欢红茶", "manual-kept");
        await Save("preference", "用户不喜欢绿茶");
        await Save("preference", "用户喜欢钢琴");
        await Save("preference", "用户喜欢茶杯");
        await Save("personal_context", "用户住在杭州");
        var hit = Assert.Single((await Query(question)).Hits);
        Assert.Equal(expected, hit.Memory.Record.Summary);
    }

    [Theory]
    [InlineData("我住哪里？", "用户住在杭州", "personal:residence")]
    [InlineData("你还记得我住在哪里吗？", "用户住在杭州", "personal:residence")]
    [InlineData("我叫什么？", "用户叫小明", "personal:name")]
    [InlineData("你记得我的名字是什么吗？", "用户叫小明", "personal:name")]
    public async Task Residence_and_name_questions_use_their_existing_fact_category(string question, string expected, string topic)
    {
        var residence = await Save("personal_context", "用户住在杭州");
        var name = await Save("personal_context", "用户叫小明");
        await Save("preference", "用户喜欢红茶");
        await Save("event", "用户住在合成城市");
        await Run("UPDATE memories SET topic_key='personal:residence' WHERE id=$r; UPDATE memories SET topic_key='personal:name' WHERE id=$n;",
            ("$r", residence.Record.Id), ("$n", name.Record.Id));
        var hit = Assert.Single((await Query(question)).Hits);
        Assert.Equal(expected, hit.Memory.Record.Summary);
        Assert.Equal(topic, hit.Memory.TopicKey);
    }

    [Theory]
    [InlineData("你喜欢什么茶？")]
    [InlineData("角色喜欢什么茶？")]
    [InlineData("你喜欢什么？")]
    [InlineData("如果我喜欢什么茶，你会怎么说？")]
    [InlineData("假设我喜欢什么茶呢？")]
    [InlineData("“我喜欢什么茶？”")]
    [InlineData("朋友问我喜欢什么茶。")]
    [InlineData("我喜欢什么茶？\n这是小说角色的台词。")]
    [InlineData("我不是问我喜欢什么茶？")]
    [InlineData("我不想知道我喜欢什么茶。")]
    public async Task Other_subject_hypothetical_or_quoted_questions_do_not_gain_user_fact_recall(string question)
    {
        await Save("preference", "用户喜欢红茶");
        Assert.Empty((await Query(question)).Hits);
    }

    [Fact]
    public async Task Own_recall_keeps_confidence_floor_current_state_and_scope_boundaries()
    {
        var current = await Save("preference", "用户喜欢红茶");
        var old = await Save("preference", "用户喜欢绿茶");
        var below = await Save("preference", "用户喜欢白茶");
        await Save("preference", "用户喜欢乌龙茶", scope: new("instance:private", "pry"));
        await Save("preference", "用户喜欢黑茶", scope: MemoryScope.ForCharacter("other"));
        await Run("UPDATE memories SET confidence=.5 WHERE id=$current; UPDATE memories SET status='superseded' WHERE id=$old; UPDATE memories SET confidence=.49 WHERE id=$below;",
            ("$current", current.Record.Id), ("$old", old.Record.Id), ("$below", below.Record.Id));
        Assert.Equal(current.Record.Id, Assert.Single((await Query("你还记得我喜欢什么茶吗？")).Hits).Memory.Record.Id);
    }

    [Fact]
    public async Task Broad_own_preference_question_stays_within_fact_kind_count_and_whole_fact_budget()
    {
        for (var index = 0; index < 20; index++) await Save("preference", "用户喜欢合成乐器" + index);
        await Save("event", "用户上周去过青海湖");
        await Save("personal_context", "用户住在杭州");
        var result = await Query("我喜欢什么？", budget: 90);
        Assert.InRange(result.Hits.Count, 1, 6);
        Assert.All(result.Hits, hit => Assert.Equal("preference", hit.Memory.Record.Kind));
        Assert.True(result.Hits.Sum(hit => new ConservativeTokenEstimator().Count(hit.Memory.Record.Summary) + 8) <= 90);
        Assert.All(result.Hits, hit => Assert.StartsWith("用户喜欢合成乐器", hit.Memory.Record.Summary));
        Assert.Equal(6, (await Query("我喜欢什么？")).Hits.Count);
    }

    [Theory]
    [InlineData("我叫什么？", "用户叫小明")]
    [InlineData("我住哪里？", "用户住在杭州")]
    public async Task Manual_canonical_facts_without_an_automatic_topic_remain_recallable(string question, string summary)
    {
        var saved = await Save("personal_context", summary);
        Assert.Empty(saved.TopicKey);
        Assert.Equal(saved.Record.Id, Assert.Single((await Query(question)).Hits).Memory.Record.Id);
    }

    [Fact]
    public async Task Explicit_category_uses_a_whole_tag_without_an_answer_dictionary_or_tag_substring_match()
    {
        var fruit = await Save("preference", "用户喜欢苹果", "水果,manual-kept");
        await Save("preference", "用户喜欢钢琴", "乐器");
        await Save("preference", "用户喜欢茶杯", "茶具");
        var hit = Assert.Single((await Query("我喜欢哪种水果？")).Hits);
        Assert.Equal(fruit.Record.Id, hit.Memory.Record.Id);
        Assert.Contains("own_fact:preference:水果", hit.Signals);
        Assert.Empty((await Query("我喜欢什么茶？")).Hits);
        Assert.Empty((await Query("我喜欢什么舞蹈？")).Hits);
    }

    [Fact]
    public async Task Current_topic_deduplication_and_whole_fact_budget_still_apply_to_recall_signals()
    {
        var first = await Save("preference", "用户喜欢红茶");
        var newer = await Save("preference", "用户喜欢黑茶");
        var wrongTopic = await Save("preference", "用户喜欢白茶");
        await Run("UPDATE memories SET topic_key='preference:synthetic-tea' WHERE id IN ($first,$newer); UPDATE memories SET topic_key='personal:name' WHERE id=$wrong;",
            ("$first", first.Record.Id), ("$newer", newer.Record.Id), ("$wrong", wrongTopic.Record.Id));
        Assert.Equal(newer.Record.Id, Assert.Single((await Query("我喜欢什么茶？")).Hits).Memory.Record.Id);
        Assert.Empty((await Query("我喜欢什么茶？", budget: 1)).Hits);
    }

    [Fact]
    public async Task Ordinary_specific_event_search_keeps_its_existing_lexical_path()
    {
        var saved = await Save("event", "用户曾在青海湖完成骑行", "青海湖");
        await Save("preference", "用户喜欢红茶");
        var hit = Assert.Single((await Query("青海湖骑行")).Hits);
        Assert.Equal(saved.Record.Id, hit.Memory.Record.Id);
        Assert.DoesNotContain(hit.Signals, signal => signal.StartsWith("own_fact:", StringComparison.Ordinal));
    }

    private async Task Run(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        await command.ExecuteNonQueryAsync(Token);
    }
}
