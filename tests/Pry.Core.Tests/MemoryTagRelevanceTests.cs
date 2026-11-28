using Pry.Core.Memory;
using Xunit;

namespace Pry.Core.Tests;

public sealed class MemoryTagRelevanceTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-memory-tags-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "memory.db");
    private MemoryDatabase _database = null!;
    private readonly MemoryScope _scope = MemoryScope.ForCharacter("pry");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _database = new(Database);
        await _database.InitializeAsync(Token);
    }

    public ValueTask DisposeAsync()
    {
        SqliteTestPools.Clear(Database);
        Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }

    private Task<MemoryContext> Query(string text) => new MemoryQueryService(_database.LongTerm)
        .RetrieveAsync(new(_scope, "fresh-room", text), Token);

    [Fact]
    public async Task Adding_unrelated_tags_does_not_hide_a_previously_relevant_fact_or_lower_its_keyword_score()
    {
        var fact = await _database.LongTerm.SaveManualAsync(_scope, "preference", "用户喜欢红茶", "", .8, token: Token);
        var before = Assert.Single((await Query("聊聊咖啡和红茶。")).Hits);
        await _database.LongTerm.SaveManualAsync(_scope, "preference", "用户喜欢红茶", "manual-kept", .8, fact.Record.Id, Token);
        var tagged = Assert.Single((await Query("聊聊咖啡和红茶。")).Hits);
        Assert.Equal(fact.Record.Id, tagged.Memory.Record.Id);
        Assert.Equal(before.Signals.Single(x => x.StartsWith("keyword:", StringComparison.Ordinal)),
            tagged.Signals.Single(x => x.StartsWith("keyword:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Descriptive_tag_still_retrieves_a_fact_without_a_body_keyword_match()
    {
        var fact = await _database.LongTerm.SaveManualAsync(_scope, "preference", "用户偏爱热饮", "咖啡", .8, token: Token);
        var hit = Assert.Single((await Query("咖啡")).Hits);
        Assert.Equal(fact.Record.Id, hit.Memory.Record.Id);
        Assert.Equal("用户偏爱热饮", hit.Memory.Record.Summary);
    }

    [Fact]
    public async Task Many_unrelated_tags_and_high_importance_do_not_make_an_unrelated_fact_relevant()
    {
        await _database.LongTerm.SaveManualAsync(_scope, "event", "用户曾在青海湖完成骑行", "manual kept travel holiday memory", 1, token: Token);
        Assert.Empty((await Query("聊聊咖啡和红茶。")).Hits);
    }
}
