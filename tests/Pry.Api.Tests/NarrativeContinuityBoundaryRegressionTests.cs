using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Pry.Api.Controllers;
using Pry.Api.Narrative;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative;
using Pry.Core.Prompting;
using Xunit;

namespace Pry.Api.Tests;

// REL-02 independent QA. Actual Host -> Compiler seam and Controller -> SQLite metadata reads;
// synthetic data only, no BackendRuntime.Start, provider, HTTP listener, model or desktop.
public sealed class NarrativeContinuityBoundaryRegressionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly NarrativeSourceResponse Valid = new("narrative_commit", "source", "original-room", null, 1, true);

    [Fact]
    public void A_small_current_scene_survives_when_a_later_oversized_cognition_exceeds_the_state_share()
    {
        var snapshot = Snapshot([new("scene-overlay", "scene", "studio", "active", 1, 1, Valid, true)]);
        var cognition = new NarrativeCognitionResponse("long", "CharacterBelief", "NarrativeProse", new string('x', 3000), "active", 1, .6, Valid);
        var units = BuildUnits(snapshot, [cognition]);
        var assembly = Compile(units, stateTokens: 100);
        Assert.True(assembly.Accepted, assembly.Detail);
        var state = Assert.Single(assembly.Segments, x => x.Name == "State");
        Assert.True(state.IsPresent);
        Assert.Contains("studio", state.EmittedText);
        Assert.DoesNotContain(cognition.Text, state.EmittedText);
        Assert.Equal(1, state.IncludedUnitCount);
        Assert.Equal(1, state.BudgetDroppedUnitCount);
        Assert.Equal("CURRENT-INPUT-DO-NOT-DROP", assembly.CurrentEventText);
        Assert.True(assembly.WithinUnifiedBudget);
    }

    [Fact]
    public void Typed_qualified_material_and_soft_feedback_remain_whole_and_invalid_sources_are_excluded()
    {
        const string qualified = "如果下雨，她并不打算出门，也没有替用户答应任何事。";
        var snapshot = Snapshot([]) with { Experiences = [new(42, "柔和地回应", "active", 3, Valid),
            new(43, "INVALID-FEEDBACK", "active", 1, Valid with { Valid = false })] };
        var cogs = new[] { new NarrativeCognitionResponse("qualified", "CharacterBelief", "NarrativeProse", qualified, "active", 1, .6, Valid),
            new NarrativeCognitionResponse("invalid", "CharacterFiction", "NarrativeProse", "INVALID-COGNITION", "active", 1, .6, Valid with { Valid = false }),
            new NarrativeCognitionResponse("low", "Proposal", "NarrativeProse", "LOW-CONFIDENCE", "active", 1, .49, Valid) };
        var units = BuildUnits(snapshot, cogs);
        Assert.Equal(2, units.Count);
        Assert.All(units, x => Assert.Equal("current-room", x.ConversationId));
        var assembly = Compile(units, stateTokens: 1800);
        var emitted = Assert.Single(assembly.Segments, x => x.Name == "State").EmittedText;
        Assert.Contains("CharacterBelief/NarrativeProse", emitted);
        Assert.Contains(qualified, emitted);
        Assert.Contains("柔性表达参考（非事实/权限/固定台词）", emitted);
        Assert.DoesNotContain("INVALID-", emitted); Assert.DoesNotContain("LOW-CONFIDENCE", emitted);
        Assert.DoesNotContain("ConfirmedAgreement", emitted); // feedback does not promote a proposition into consent
    }

    [Fact]
    public async Task Reading_continuity_and_cognition_metadata_of_an_unused_character_does_not_register_or_import_state()
    {
        var directory = Path.Combine(Path.GetTempPath(), "qa-meta-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); var path = Path.Combine(directory, "memory.db");
        try
        {
            var database = new MemoryDatabase(path); await database.InitializeAsync(Token);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["Pry:ReplyEngine"] = "narrator", ["Pry:ExperimentalNarrator"] = "true",
                ["Pry:NarrativeProposalVersion"] = "2", ["Pry:DataDirectory"] = directory }).Build();
            var runtime = new BackendRuntime(config, null!, NullLogger<BackendRuntime>.Instance);
            typeof(BackendRuntime).GetField("_characters", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(runtime,
                new CharacterDefinition[] { new() { Id = "unused", Name = "Synthetic", Identity = "synthetic", Personality = "synthetic", SpeechStyle = "synthetic" } });
            using var host = new NarrativeHost(database, runtime, config, new ReplyEngineOptions(config));
            var controller = new NarrativeContinuityController(host, database, new CompanionOperationCoordinator(TimeProvider.System));
            var before = await Counts(path);
            var snapshot = await controller.Get("unused", Token);
            Assert.Equal("unused", snapshot.CharacterId); Assert.Empty(snapshot.InstanceId);
            Assert.False(snapshot.LifePolicy.Enabled); Assert.Equal(7200, snapshot.LifePolicy.SceneIntervalSeconds);
            var page = await controller.Cognitions("unused", limit: 40, token: Token);
            Assert.Empty(page.Items); Assert.Null(page.NextCursor);
            Assert.Equal(before, await Counts(path));
            Assert.Equal(new long[] { 0, 0, 0, 0, 0 }, before);
            Assert.Null(runtime.LoadedComponents); // read paths must not load a model
        }
        finally { SqliteTestPools.Clear(path); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Deleting_a_source_room_invalidates_a_cross_room_commit_that_inherited_its_overlay()
    {
        var directory = Path.Combine(Path.GetTempPath(), "qa-cross-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); var path = Path.Combine(directory, "memory.db");
        try
        {
            var database = new MemoryDatabase(path); await database.InitializeAsync(Token);
            await database.EnsureConversationAsync("room-a", "role", Token); await database.EnsureConversationAsync("room-b", "role", Token);
            var message = await database.AddMessageAsync("room-a", ChatRole.User, "SENSITIVE-SOURCE-SCENE", null, Token);
            await Execute(path, """
                INSERT INTO character_instance(local_user_id,character_id,instance_id,provenance,mapping_contract_version)
                  VALUES('local','role','instance',0,1);
                INSERT INTO narrative_continuity_state(instance_id,canon_hash,updated_at) VALUES('instance','canon','2026-11-17T00:00:00Z');
                INSERT INTO narrative_life_policy(instance_id) VALUES('instance');
                """);
            foreach (var (commit, room, version) in new[] { ("source-a", "room-a", 0), ("derived-b", "room-b", 1) })
            {
                await using var connection = new SqliteConnection($"Data Source={path};Pooling=False"); await connection.OpenAsync(Token);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO narrative_entries(commit_id,instance_id,conversation_id,batch_id,narrative_prose,actions_json,
                      processed_through_seq,perceived_input_seqs,consumed_input_seqs,expected_story_version,deletion_epoch,
                      ownership_epoch,contract_version,content_hash,committed_by_writer,committed_at_utc,proposal_id,max_outbound_segments)
                      VALUES($commit,'instance',$room,$commit,'SENSITIVE-SOURCE-SCENE','[]',1,'1','1',$version,0,1,1,'fixture-hash','fixture','2026-11-17T00:00:00Z',$commit,1);
                    INSERT INTO narrative_commit_state VALUES($commit,'instance',1,0,NULL,0);
                    """;
                command.Parameters.AddWithValue("$commit", commit); command.Parameters.AddWithValue("$room", room); command.Parameters.AddWithValue("$version", version);
                await command.ExecuteNonQueryAsync(Token);
            }
            var source = Valid with { Id = "source-a", ConversationId = "room-a" };
            var snapshot = Snapshot([new("overlay-a", "scene", "SENSITIVE-SOURCE-SCENE", "active", 1, 0, source, true)]);
            var dependencies = (IReadOnlyList<NarrativeSourceDependency>)typeof(NarrativeHost).GetMethod("ContextDependencies", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [snapshot, Array.Empty<NarrativeCognitionResponse>(), Array.Empty<long>(), Array.Empty<NarrativeContextUnit>()])!;
            var dependency = Assert.Single(dependencies, x => x.Kind == "commit" && x.Id == "source-a");
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync(Token); await using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO narrative_dependencies VALUES('derived-b','commit',$source,$revision)";
                command.Parameters.AddWithValue("$source", dependency.Id); command.Parameters.AddWithValue("$revision", dependency.Revision);
                await command.ExecuteNonQueryAsync(Token);
            }
            Assert.NotNull(await database.DeleteMessageAsync("room-a", message, Token));
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync(Token); await using var command = connection.CreateCommand();
                command.CommandText = "SELECT narrative_prose FROM narrative_entries WHERE commit_id='derived-b'";
                Assert.DoesNotContain("SENSITIVE-SOURCE-SCENE", (string)(await command.ExecuteScalarAsync(Token))!);
                command.CommandText = "SELECT COUNT(*) FROM narrative_invalidations WHERE commit_id='derived-b'";
                Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync(Token)));
            }
        }
        finally { SqliteTestPools.ClearAndDeleteRoot(path, directory); }
    }

    private static NarrativeContinuityResponse Snapshot(IReadOnlyList<NarrativeOverlayResponse> overlays) =>
        new("role", "instance", 1, 1, "studio", null, null, overlays, [], [], new(0, false, 7200), new("idle", "awaiting_due", null, null, 0));
    private static IReadOnlyList<NarrativeContextUnit> BuildUnits(NarrativeContinuityResponse snapshot, IReadOnlyList<NarrativeCognitionResponse> cogs) =>
        (IReadOnlyList<NarrativeContextUnit>)typeof(NarrativeHost).GetMethod("BuildContinuityUnits", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [snapshot, cogs, "current-room"])!;
    private static NarrativeContextAssembly Compile(IReadOnlyList<NarrativeContextUnit> units, int stateTokens)
    {
        var request = new NarrativeRequest { InstanceId = CharacterInstanceId.Create("instance"), ConversationId = "current-room", BatchId = "batch",
            Inputs = [new InputRef(1, "42", "current-room")], Trigger = NarrativeTriggerKind.UserInput, StoryVersion = 0, DeletionEpoch = 0, OwnershipEpoch = 1,
            IssuedByWriter = "qa", IssuedAtUtc = DateTimeOffset.UnixEpoch, ProcessedThroughAtIssue = ProcessedThroughSeq.Nothing };
        return new NarrativeContextCompiler().Compile(request, new NarrativeContextPayloads { Identity = "Synthetic stable identity",
            OutputRules = ModelNarrator.RulesForVersion(2), Budget = ContextBudget.ForModelWindow(32768, 2048) with { StateTokens = stateTokens },
            CurrentEvent = new("input:42", "current-room", "CURRENT-INPUT-DO-NOT-DROP"), ContinuityUnits = units });
    }
    private static async Task<long[]> Counts(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False"); await connection.OpenAsync(Token);
        var result = new List<long>();
        foreach (var table in new[] { "character_instance", "narrative_continuity_state", "narrative_life_policy", "narrative_inheritance", "narrative_entries" })
        { await using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM " + table; result.Add(Convert.ToInt64(await command.ExecuteScalarAsync(Token))); }
        return result.ToArray();
    }
    private static async Task Execute(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False"); await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand(); command.CommandText = "PRAGMA foreign_keys=ON;" + sql;
        await command.ExecuteNonQueryAsync(Token);
    }
}
