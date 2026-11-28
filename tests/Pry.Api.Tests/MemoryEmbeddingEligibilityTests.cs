using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class MemoryEmbeddingEligibilityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Perfect_synthetic_vectors_cannot_bypass_status_confidence_or_character_scope()
    {
        await using var host = await Fixture.CreateAsync(Token);
        var scope = MemoryScope.ForCharacter("pry");
        var eligible = await host.Database.LongTerm.SaveManualAsync(scope, "event", "合成合格资料", "", .8, token: Token);
        var low = await host.Database.LongTerm.SaveManualAsync(scope, "event", "合成低置信资料", "", 1, token: Token);
        var orphan = await host.Database.LongTerm.SaveManualAsync(scope, "event", "合成孤立资料", "", 1, token: Token);
        var superseded = await host.Database.LongTerm.SaveManualAsync(scope, "event", "合成已更正资料", "", 1, token: Token);
        var archived = await host.Database.LongTerm.SaveManualAsync(scope, "event", "合成归档资料", "", 1, token: Token);
        await host.Database.LongTerm.SaveManualAsync(new("instance:private-pry", "pry"), "event", "同角色独立实例私密资料", "", 1, token: Token);
        await host.Database.LongTerm.SaveManualAsync(MemoryScope.ForCharacter("other"), "event", "另一角色私密资料", "", 1, token: Token);
        await host.RunAsync("""
            UPDATE memories SET confidence=.5 WHERE id=$eligible;
            UPDATE memories SET confidence=.49 WHERE id=$low;
            UPDATE memories SET status='orphaned' WHERE id=$orphan;
            UPDATE memories SET status='superseded' WHERE id=$superseded;
            UPDATE memories SET status='archived' WHERE id=$archived;
            """, Token, ("$eligible", eligible.Record.Id), ("$low", low.Record.Id),
            ("$orphan", orphan.Record.Id), ("$superseded", superseded.Record.Id), ("$archived", archived.Record.Id));

        // Every provider response is the same [1,0], so all semantic similarities are perfect.
        // Exclusion must therefore be the real eligibility gate rather than an unrelated score failure.
        var found = await host.SearchAsync("独立向量查询", Token);
        Assert.Equal(eligible.Record.Id, Assert.Single(found).Id);
        Assert.True(host.ProviderCalls > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forget_during_embedding_request_never_returns_the_old_keyword_snapshot(bool providerFails)
    {
        await using var host = await Fixture.CreateAsync(Token);
        var memory = await host.Database.LongTerm.SaveManualAsync(MemoryScope.ForCharacter("pry"),
            "preference", "用户喜欢咖啡", "", .8, token: Token);
        await host.Database.UpsertMemoryEmbeddingAsync(new(memory.Record.Id, memory.Record.Summary, memory.Record.Tags), "synthetic-vector", [1, 0], Token);
        host.HoldQuery = "咖啡";
        host.FailHeldQuery = providerFails;
        var searching = host.SearchAsync("咖啡", Token);
        try
        {
            await host.QueryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            using var deleted = await host.Http.DeleteAsync($"api/v1/memories/{memory.Record.Id}?characterId=pry", Token);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }
        finally { host.ReleaseQuery.TrySetResult(); }
        Assert.Empty(await searching);
    }

    [Fact]
    public async Task Stale_vector_left_beyond_one_index_batch_cannot_rank_the_changed_current_fact()
    {
        await using var host = await Fixture.CreateAsync(Token, stopBackgroundIndexing: true);
        var scope = MemoryScope.ForCharacter("pry");
        // A search only indexes 32 rows; leave the final dirty vector outside that bounded batch.
        for (var index = 0; index < 32; index++)
            await host.Database.LongTerm.SaveManualAsync(scope, "event", "合成前置条目" + index, "", 0, token: Token);
        var changed = await host.Database.LongTerm.SaveManualAsync(scope, "event", "用户曾在北极散步", "", 1, token: Token);
        await host.Database.UpsertMemoryEmbeddingAsync(new(changed.Record.Id, "用户喜欢咖啡", ""), "synthetic-vector", [1, 0], Token);
        var found = await host.SearchAsync("咖啡", Token);
        Assert.Contains(await host.Database.ListPendingMemoryEmbeddingsAsync("synthetic-vector", 512, Token), x => x.Id == changed.Record.Id);
        Assert.DoesNotContain(found, x => x.Id == changed.Record.Id);
    }

    [Theory]
    [InlineData("status='orphaned'")]
    [InlineData("status='superseded'")]
    [InlineData("status='archived'")]
    [InlineData("confidence=.49")]
    public async Task Losing_retrieval_eligibility_advances_scope_epoch_for_inflight_contexts(string transition)
    {
        await using var host = await Fixture.CreateAsync(Token);
        var scope = MemoryScope.ForCharacter("pry");
        var memory = await host.Database.LongTerm.SaveManualAsync(scope, "event", "合成资格变化资料", "", 1, token: Token);
        var revision = await host.Database.LongTerm.RevisionAsync(scope, Token);
        // Direct SQL constructs the same update made by an asynchronous state producer.
        await host.RunAsync("UPDATE memories SET " + transition + " WHERE id=$id", Token, ("$id", memory.Record.Id));
        Assert.True(await host.Database.LongTerm.RevisionAsync(scope, Token) > revision);
        Assert.Empty(await host.SearchAsync("独立向量查询", Token));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-embedding-qual-" + Guid.NewGuid().ToString("N"));
        private readonly WebApplication _provider;
        private WebApplication _app = null!;
        private int _calls;
        public int ProviderCalls => Volatile.Read(ref _calls);
        public string? HoldQuery { get; set; }
        public bool FailHeldQuery { get; set; }
        public TaskCompletionSource QueryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseQuery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpClient Http { get; private set; } = null!;
        public MemoryDatabase Database => _app.Services.GetRequiredService<MemoryDatabase>();
        private string DatabasePath => Path.Combine(_root, "memory.db");

        private Fixture(WebApplication provider) => _provider = provider;

        public static async Task<Fixture> CreateAsync(CancellationToken token, bool stopBackgroundIndexing = false)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var fixture = new Fixture(builder.Build());
            fixture._provider.MapPost("/v1/embeddings", async (HttpContext context) =>
            {
                Interlocked.Increment(ref fixture._calls);
                using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                if (body.RootElement.GetProperty("input").GetString() == fixture.HoldQuery)
                {
                    fixture.QueryEntered.TrySetResult();
                    await fixture.ReleaseQuery.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                    if (fixture.FailHeldQuery)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsJsonAsync(new { error = "synthetic unavailable" }, context.RequestAborted);
                        return;
                    }
                }
                await context.Response.WriteAsJsonAsync(new { data = new[] { new { embedding = new float[] { 1, 0 } } } }, context.RequestAborted);
            });
            try
            {
                await fixture._provider.StartAsync(token);
                var endpoint = fixture._provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                fixture._app = await BackendApplication.BuildAsync(configure: host =>
                {
                    host.Configuration["Pry:DataDirectory"] = fixture._root;
                    host.Configuration["Pry:ModelsDirectory"] = Path.Combine(fixture._root, "models");
                    host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                    host.Logging.ClearProviders();
                }, token: token);
                await fixture._app.StartAsync(token);
                // This one case requires the 33rd stale row to remain beyond the
                // search's 32-row batch. Stop only the automatic hosted drain,
                // before enabling embeddings; keep the real search/index path.
                if (stopBackgroundIndexing)
                    await fixture._app.Services.GetRequiredService<MemoryEmbeddingService>().StopAsync(token);
                fixture.Http = fixture._app.CreateBackendHttpClient();
                var runtime = fixture._app.Services.GetRequiredService<BackendRuntime>();
                await runtime.ApplyPreferencesSnapshotAsync(runtime.Preferences with
                {
                    ActiveEmbeddingModelId = "synthetic-vector",
                    CustomModels = [new ModelProfile { Id = "synthetic-vector", DisplayName = "synthetic-vector", ModelName = "synthetic-vector",
                        Provider = "openai-compatible", BaseUrl = endpoint + "/v1", ContextSize = 2048, MaxOutputTokens = 1,
                        Capabilities = new(false, Embeddings: true) }]
                }, token);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        public async Task<MemoryRecord[]> SearchAsync(string query, CancellationToken token) =>
            await Http.GetFromJsonAsync<MemoryRecord[]>($"api/v1/memories?characterId=pry&query={Uri.EscapeDataString(query)}", token) ?? [];

        public async Task RunAsync(string sql, CancellationToken token, params (string Name, object Value)[] parameters)
        {
            await using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            await command.ExecuteNonQueryAsync(token);
        }

        public async ValueTask DisposeAsync()
        {
            ReleaseQuery.TrySetResult();
            Http?.Dispose();
            if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
            await _provider.StopAsync();
            await _provider.DisposeAsync();
            SqliteTestPools.ClearAndDeleteRoot(DatabasePath, _root);
        }
    }
}
