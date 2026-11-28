using Microsoft.Data.Sqlite;
using Pry.Contracts;
using Pry.Core.Memory;
using Xunit;

namespace Pry.Core.Tests;

// Independent frozen-contract checks against actual SQLite methods. All rows below are
// synthetic storage fixtures, not proof of production delivery or model behavior.
public sealed class NarrativeContinuityDatabaseContractTests : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qa-contract-" + Guid.NewGuid().ToString("N"));
    private string PathOfDb => Path.Combine(_root, "memory.db");
    private MemoryDatabase Database => new(PathOfDb);
    public async ValueTask InitializeAsync() { Directory.CreateDirectory(_root); await Database.InitializeAsync(Token); }
    public ValueTask DisposeAsync() { SqliteTestPools.Clear(PathOfDb); if (Directory.Exists(_root)) Directory.Delete(_root, true); return ValueTask.CompletedTask; }

    [Fact]
    public async Task All_kind_and_first_cursor_empty_query_values_are_equivalent_to_omitted_values_and_limit100_is_supported()
    {
        var empty = await Database.ListNarrativeCognitionsAsync("unused", "", "", 40, Token);
        Assert.Empty(empty.Items); Assert.Null(empty.NextCursor);
        var omitted = await Database.ListNarrativeCognitionsAsync("unused", null, null, 100, Token);
        Assert.Empty(omitted.Items); Assert.Null(omitted.NextCursor);
    }

    [Fact]
    public async Task Positive_and_negative_clicks_return_the_approved_rejected_wire_vocabulary_and_can_be_revoked()
    {
        var message = await SeedSource();
        var before = await Database.GetNarrativeFeedbackAsync("room-a", message, Token);
        Assert.True(before.Eligible); Assert.Equal("none", before.State);
        await Database.SetNarrativeFeedbackAsync("room-a", message, new(true, "approve-key", before.Revision), Token);
        var positive = await Database.GetNarrativeFeedbackAsync("room-a", message, Token);
        Assert.Equal("approved", positive.State);
        await Database.SetNarrativeFeedbackAsync("room-a", message, new(false, "reject-key", positive.Revision), Token);
        var negative = await Database.GetNarrativeFeedbackAsync("room-a", message, Token);
        Assert.Equal("rejected", negative.State);
        await Database.RevokeNarrativeFeedbackAsync("room-a", message, new(negative.Revision, "revoke-key"), Token);
        Assert.Equal("revoked", (await Database.GetNarrativeFeedbackAsync("room-a", message, Token)).State);
    }

    [Fact]
    public async Task Narrative_sources_use_the_frozen_source_kind_and_cognition_text_keeps_the_original_condition()
    {
        await SeedSource();
        await Execute("""
            INSERT INTO narrative_overlays(id,instance_id,conversation_id,domain,text,source_commit_id,source_revision,
              base_canon_revision,revision,applied_state_revision,status)
              VALUES('overlay','instance','room-a','scene','studio','source-a',1,1,1,0,'active');
            INSERT INTO narrative_cognitions(id,instance_id,conversation_id,kind,origin,claim,source_quote,confidence,
              status,revision,source_commit_id,source_revision)
              VALUES('cog','instance','room-a',2,3,'出门','如果下雨，她并不打算出门。',0.6,'active',1,'source-a',1);
            """);
        var snapshot = await Database.GetNarrativeContinuityAsync("role", "instance", Token);
        Assert.Equal("narrative_commit", Assert.Single(snapshot!.Overlays).Source.Kind);
        var cognition = Assert.Single((await Database.ListNarrativeCognitionsAsync("instance", limit: 40, ct: Token)).Items);
        Assert.Contains("如果下雨，她并不打算出门。", cognition.Text);
        Assert.Equal("narrative_commit", cognition.Source.Kind);
    }

    private async Task<long> SeedSource()
    {
        await Database.EnsureConversationAsync("room-a", "role", Token);
        var message = await Database.AddMessageAsync("room-a", ChatRole.Assistant, "先歇一会儿吧。", null, Token);
        await Execute("""
            INSERT INTO character_instance(local_user_id,character_id,instance_id,provenance,mapping_contract_version)
              VALUES('local','role','instance',0,1);
            INSERT INTO narrative_continuity_state(instance_id,canon_hash,updated_at) VALUES('instance','canon','2026-11-17T00:00:00Z');
            INSERT INTO narrative_life_policy(instance_id) VALUES('instance');
            INSERT INTO narrative_entries(commit_id,instance_id,conversation_id,batch_id,narrative_prose,actions_json,
              processed_through_seq,perceived_input_seqs,consumed_input_seqs,expected_story_version,deletion_epoch,
              ownership_epoch,contract_version,content_hash,committed_by_writer,committed_at_utc,proposal_id,max_outbound_segments)
              VALUES('source-a','instance','room-a','batch','她坐下说：先歇一会儿吧。','[]',1,'1','1',0,0,1,1,'fixture-hash','fixture','2026-11-17T00:00:00Z','proposal',1);
            INSERT INTO narrative_commit_state VALUES('source-a','instance',1,0,NULL,0);
            """);
        await using var connection = new SqliteConnection($"Data Source={PathOfDb};Pooling=False"); await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO narrative_outbox(commit_id,action_id,segment_index,instance_id,conversation_id,state,text,ownership_epoch,delivered_message_id)
              VALUES('source-a','action',0,'instance','room-a',1,'先歇一会儿吧。',1,$message)
            """;
        command.Parameters.AddWithValue("$message", message.ToString()); await command.ExecuteNonQueryAsync(Token);
        return message;
    }
    private async Task Execute(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={PathOfDb};Pooling=False"); await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand(); command.CommandText = "PRAGMA foreign_keys=ON;" + sql;
        await command.ExecuteNonQueryAsync(Token);
    }
}
