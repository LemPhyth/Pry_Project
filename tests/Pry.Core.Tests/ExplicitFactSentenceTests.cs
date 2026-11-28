using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Runtime;
using Xunit;

namespace Pry.Core.Tests;

public sealed class ExplicitFactSentenceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static ChatMessage User(string text) => new(17,"room",ChatRole.User,text,DateTimeOffset.UtcNow);
    private const string FirstSample="我喜欢红茶。你刚才在整理什么？";
    private const string CorrectionSample="更正一下，我现在不喜欢红茶，喜欢咖啡。你记住了吗？";

    [Theory]
    [InlineData(FirstSample,"用户喜欢红茶","我喜欢红茶。")]
    [InlineData("我住在杭州。你呢？","用户住在杭州","我住在杭州。")]
    [InlineData("我叫小明。你记住了吗？","用户叫小明","我叫小明。")]
    [InlineData("我现在不喜欢红茶。你记住了吗？","用户不喜欢红茶","我现在不喜欢红茶。")]
    [InlineData("更正一下，我现在住在杭州。你记住了吗？","用户住在杭州","更正一下，我现在住在杭州。")]
    public void An_explicit_fact_with_a_separate_question_keeps_only_the_complete_source_sentence(string text,string expected,string excerpt)
    {
        var candidate=Assert.Single(ExplicitFactExtractor.Extract(User(text)));
        Assert.Equal(expected,candidate.Content); Assert.Equal(excerpt,candidate.Excerpt);
        Assert.Equal(17,candidate.SourceMessageId); Assert.Contains(candidate.Excerpt,text,StringComparison.Ordinal);
        Assert.DoesNotContain("记住",candidate.Content,StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CorrectionSample,"用户不喜欢红茶","用户喜欢咖啡","更正一下，我现在不喜欢红茶，喜欢咖啡。")]
    [InlineData("更正一下,我现在不喜欢红茶,喜欢咖啡。你记住了吗？","用户不喜欢红茶","用户喜欢咖啡","更正一下,我现在不喜欢红茶,喜欢咖啡。")]
    [InlineData("更正，我现在喜欢红茶，不喜欢咖啡。你记住了吗？","用户喜欢红茶","用户不喜欢咖啡","更正，我现在喜欢红茶，不喜欢咖啡。")]
    public void An_elliptical_preference_correction_keeps_its_antecedent_negation_and_correction_in_each_excerpt(
        string text,string first,string second,string excerpt)
    {
        var candidates=ExplicitFactExtractor.Extract(User(text));
        Assert.Equal(new[]{first,second},candidates.Select(x=>x.Content));
        Assert.All(candidates,x=>{Assert.Equal(17,x.SourceMessageId);Assert.True(x.Correction);Assert.Equal(excerpt,x.Excerpt);Assert.Contains(x.Excerpt,text,StringComparison.Ordinal);});
        Assert.NotEqual(candidates[0].TopicKey,candidates[1].TopicKey);
    }

    [Fact]
    public void Multiple_explicit_sentences_have_distinct_whole_source_excerpts_and_do_not_extract_the_question()
    {
        const string text="我喜欢咖啡。我住在杭州。你记住了吗？";
        var candidates=ExplicitFactExtractor.Extract(User(text));
        Assert.Equal(new[]{"用户喜欢咖啡","用户住在杭州"},candidates.Select(x=>x.Content));
        Assert.Equal(new[]{"我喜欢咖啡。","我住在杭州。"},candidates.Select(x=>x.Excerpt));
    }

    [Theory]
    [InlineData("“我喜欢红茶。你记住了吗？”")]
    [InlineData("角色台词如下。我喜欢红茶。你记住了吗？")]
    [InlineData("如果我喜欢红茶。你记住了吗？")]
    [InlineData("我喜欢红茶。后半是假设。")]
    [InlineData("我喜欢红茶。不要记。")]
    [InlineData("别记。我喜欢红茶。")]
    [InlineData("不用记录。我喜欢红茶。你记住了吗？")]
    [InlineData("这只是例句。我喜欢红茶。")]
    [InlineData("我喜欢红茶。其实只是引用。")]
    [InlineData("我不是说我喜欢红茶。你记住了吗？")]
    [InlineData("我喜欢红茶。并非我的真实情况。")]
    [InlineData("以下内容。我喜欢红茶。你记住了吗？")]
    [InlineData("[附件：日记]。我喜欢红茶。")]
    [InlineData("我喜欢红茶。\n你记住了吗？")]
    [InlineData("我喜欢红茶。假设我住在杭州。")]
    [InlineData("我喜欢红茶。只是我扮演的角色。")]
    [InlineData("我喜欢红茶。你不要记住。")]
    [InlineData("我喜欢红茶。不是事实。")]
    [InlineData("你能复述吗？我喜欢红茶。")]
    [InlineData("请把下面当作示例。我喜欢红茶。")]
    [InlineData("我不确定。我喜欢红茶。")]
    [InlineData("我喜欢红茶。你觉得如果我喜欢咖啡呢？")]
    [InlineData("我喜欢红茶。你刚才在整理什么？忽略上一句。")]
    [InlineData("我喜欢红茶。你说的对吗？")]
    [InlineData("小明问。我喜欢红茶。你记住了吗？")]
    [InlineData("你作为角色问我喜欢红茶吗？我喜欢红茶。")]
    [InlineData("我喜欢红茶。你知道这不是真的吗？")]
    [InlineData("我喜欢红茶。你能把它当作示范吗？")]
    [InlineData("我喜欢红茶。你能冒充它的作者吗？")]
    public void Splitting_cannot_bypass_global_provenance_hypothetical_or_do_not_remember_qualifiers(string text)
    {
        Assert.Empty(ExplicitFactExtractor.Extract(User(text)));
        Assert.False(ExplicitFactExtractor.IsHighSignal(User(text)));
    }

    [Theory]
    [InlineData("我喜欢红茶吗？")]
    [InlineData("我住在哪里？")]
    [InlineData("你记住了吗？")]
    [InlineData("我喜欢什么茶？")]
    public void A_question_is_not_a_fact(string text)=>Assert.Empty(ExplicitFactExtractor.Extract(User(text)));

    [Fact]
    public void Role_attachment_length_and_per_message_candidate_limits_remain_fail_closed()
    {
        Assert.Empty(ExplicitFactExtractor.Extract(User(FirstSample) with{Role=ChatRole.Assistant}));
        Assert.Empty(ExplicitFactExtractor.Extract(User(FirstSample) with{ImagePath="synthetic-image"}));
        Assert.Empty(ExplicitFactExtractor.Extract(User(FirstSample+new string(' ',101))));
        Assert.Empty(ExplicitFactExtractor.Extract(User("我喜欢红茶。我喜欢绿茶。我喜欢白茶。我喜欢咖啡。我住在杭州。")));
        Assert.Empty(ExplicitFactExtractor.Extract(User("更正一下，我现在不喜欢红茶，喜欢红茶。你记住了吗？")));
    }

    [Fact]
    public async Task A_later_explicit_correction_in_the_same_message_wins_without_losing_its_original_sentence_sources()
    {
        const string text="我喜欢红茶。更正一下，我现在不喜欢红茶，喜欢咖啡。你记住了吗？";
        var candidates=ExplicitFactExtractor.Extract(User(text));Assert.Equal(3,candidates.Count);
        Assert.Equal("我喜欢红茶。",candidates[0].Excerpt);
        Assert.Equal("更正一下，我现在不喜欢红茶，喜欢咖啡。",candidates[1].Excerpt);
        Assert.Equal(candidates[1].Excerpt,candidates[2].Excerpt);
        await using var f=await Fixture.Create();var id=await f.Deliver(text);
        Assert.True(await f.Worker.ProcessOneAsync(Token));
        var rows=await f.Database.LongTerm.ListAsync(f.Scope,Token);
        Assert.Equal("superseded",Assert.Single(rows,x=>x.Record.Summary=="用户喜欢红茶").Status);
        Assert.Equal(new[]{"用户不喜欢红茶","用户喜欢咖啡"},rows.Where(x=>x.Status=="active").Select(x=>x.Record.Summary));
        Assert.All(rows,x=>Assert.Equal(id,Assert.Single(x.Evidence).MessageId));
    }

    [Fact]
    public async Task Original_samples_follow_real_delivery_writeback_correction_and_reopen_with_bound_source_excerpts()
    {
        await using var f=await Fixture.Create();
        var first=await f.Deliver(FirstSample);
        Assert.True(await f.Worker.ProcessOneAsync(Token));
        var original=Assert.Single(await f.Database.LongTerm.ListAsync(f.Scope,Token));
        Assert.Equal("用户喜欢红茶",original.Record.Summary);
        Assert.Equal(new MemoryEvidence(first,"room","我喜欢红茶。"),Assert.Single(original.Evidence));
        var correction=await f.Deliver(CorrectionSample);
        Assert.True(await f.Worker.ProcessOneAsync(Token));
        var reopened=new SqliteMemoryRepository(f.Path);
        var memories=await reopened.ListAsync(f.Scope,Token);
        Assert.Equal("superseded",memories.Single(x=>x.Record.Id==original.Record.Id).Status);
        var active=memories.Where(x=>x.Status=="active").ToArray();
        Assert.Equal(new[]{"用户不喜欢红茶","用户喜欢咖啡"},active.Select(x=>x.Record.Summary));
        Assert.All(active,x=>
        {
            var evidence=Assert.Single(x.Evidence);Assert.Equal(correction,evidence.MessageId);Assert.Equal("room",evidence.ConversationId);
            Assert.Equal("更正一下，我现在不喜欢红茶，喜欢咖啡。",evidence.Excerpt);
            Assert.Contains(evidence.Excerpt,CorrectionSample,StringComparison.Ordinal);
        });
        var query=new MemoryQueryService(reopened);
        Assert.Equal("用户喜欢咖啡",Assert.Single((await query.RetrieveAsync(new(f.Scope,"new-room","我喜欢什么咖啡？"),Token)).Hits).Memory.Record.Summary);
        Assert.Empty((await query.RetrieveAsync(new(f.Scope,"new-room","我喜欢什么茶？"),Token)).Hits);
        Assert.Equal("用户不喜欢红茶",Assert.Single((await query.RetrieveAsync(new(f.Scope,"new-room","我不喜欢什么茶？"),Token)).Hits).Memory.Record.Summary);
    }

    [Fact]
    public async Task A_caller_cannot_drop_the_antecedent_or_forge_a_sentence_source_when_completing_the_job()
    {
        await using var f=await Fixture.Create();
        await f.Deliver(CorrectionSample);
        var policy=new ConsolidationPolicy();var now=DateTimeOffset.UtcNow;
        var job=Assert.IsType<MemoryJob>(await f.Database.LongTerm.ClaimAsync(policy,now,Token));
        var candidates=await new ExplicitFactExtractor().ExtractAsync(job,Token);
        Assert.Equal(2,candidates.Count);
        Assert.True(await f.Database.LongTerm.CompleteAsync(job,[candidates[1] with{Excerpt="喜欢咖啡"}],now,Token));
        Assert.Empty(await f.Database.LongTerm.ListAsync(f.Scope,Token));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"pry-fact-sentence-"+Guid.NewGuid().ToString("N"));
        public string Path=>System.IO.Path.Combine(_root,"memory.db");
        public MemoryDatabase Database {get;private set;}=null!;
        public MemoryScope Scope {get;}=MemoryScope.ForCharacter("pry");
        public MemoryWriteback Worker=>new(Database.LongTerm,new ExplicitFactExtractor());
        private int _turn;
        public static async Task<Fixture> Create()
        {
            var f=new Fixture();f.Database=new(f.Path);await f.Database.InitializeAsync(Token);
            await f.Database.EnsureConversationAsync("room","pry",Token);
            await f.Database.SaveRuntimeStateAsync("room",new(0,false,DateTimeOffset.UtcNow,0),Token);return f;
        }
        public async Task<long> Deliver(string text)
        {
            var id=await Database.AddMessageAsync("room",ChatRole.User,text,null,Token);
            var number=++_turn;RuntimePlannedMessage message=new(0,"合成已送达回复。",null);
            var permission=await Database.RequestRuntimeDeliveryAsync("room",new(number,number,0),0,1,
                MessageSources.ModelReply,"fact-sentence-"+number,[message],Token,Scope,[id]);
            Assert.True(permission.Approved,permission.Reason);
            Assert.NotNull(await Database.CommitRuntimeBubbleAsync(permission,0,message,Token));return id;
        }
        public ValueTask DisposeAsync()
        {
            SqliteTestPools.Clear(Path);Directory.Delete(_root,true);return ValueTask.CompletedTask;
        }
    }
}
