using Microsoft.Data.Sqlite;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative;
using Pry.Core.Narrative.Storage;
using Xunit;

namespace Pry.Core.Tests;

public sealed class NarrativeContinuityManagementTests : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Instance = "continuity-management-instance";
    private const string Character = "synthetic-character";
    private const string Room = "synthetic-room";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-continuity-management-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_root, "memory.db");
    private MemoryDatabase _db = null!;
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
    public async ValueTask InitializeAsync()
    {
        _db = new(DbPath); await _db.InitializeAsync(Token);
        using var store = new NarrativeSqliteStore(DbPath); await store.InitializeAsync(Token);
        await store.RegisterInstanceAsync(new CharacterInstanceKey { LocalUserId = "local", CharacterId = Character },
            CharacterInstanceId.Create(Instance), InstanceProvenance.HostBound, cancellationToken: Token);
        await _db.EnsureConversationAsync(Room, Character, Token);
        await _db.EnsureContinuityAsync(Instance, "canon-a", Now, Token);
    }
    public ValueTask DisposeAsync() { SqliteTestPools.Clear(DbPath); Directory.Delete(_root, true); return ValueTask.CompletedTask; }
    private async Task<NarrativeContinuityResponse> Snapshot() => Assert.IsType<NarrativeContinuityResponse>(await _db.GetNarrativeContinuityAsync(Character, Instance, Token));
    private async Task<SqliteConnection> Open()
    { var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, ForeignKeys = true, Pooling = false }.ToString()); await connection.OpenAsync(Token); return connection; }
    private async Task Execute(string sql, params (string Key, object? Value)[] parameters)
    {
        await using var connection = await Open(); await using var command = connection.CreateCommand(); command.CommandText = sql;
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(Token);
    }
    private async Task<object?> Scalar(string sql)
    { await using var connection = await Open(); await using var command = connection.CreateCommand(); command.CommandText = sql; return await command.ExecuteScalarAsync(Token); }
    private async Task SeedCommit(string commit, bool native = true, long canon = 1)
    {
        await Execute("""
            INSERT INTO narrative_entries VALUES($commit,$instance,$room,$commit,'她没有同意出门，只考虑如果天晴再画画。','[]',0,'','',0,0,1,1,'hash','host',$now,$commit,1);
            """, ("$commit", commit), ("$instance", Instance), ("$room", Room), ("$now", Now.ToString("O")));
        if (native) await Execute("INSERT INTO narrative_commit_state(commit_id,instance_id,canon_revision,state_revision) VALUES($commit,$instance,$canon,0)",
            ("$commit", commit), ("$instance", Instance), ("$canon", canon));
    }
    private async Task<long> Delivered(string commit, string text = "好呀。", bool native = true, int outboxState = 1)
    {
        await SeedCommit(commit, native);
        var message = await _db.AddMessageAsync(Room, ChatRole.Assistant, text, null, Token);
        await Execute("""
            INSERT INTO narrative_outbox(commit_id,action_id,segment_index,instance_id,conversation_id,state,text,ownership_epoch,delivered_message_id)
            VALUES($commit,'reply',0,$instance,$room,$state,$text,1,$message)
            """, ("$commit", commit), ("$instance", Instance), ("$room", Room), ("$state", outboxState), ("$text", text), ("$message", message));
        return message;
    }
    private async Task SeedCognition(string id, string commit, CognitionKind kind = CognitionKind.Proposal)
    {
        await Execute("""
            INSERT INTO narrative_cognitions(id,instance_id,conversation_id,kind,origin,claim,source_quote,confidence,status,source_commit_id,source_revision)
            VALUES($id,$instance,$room,$kind,3,'画画','她没有同意出门，只考虑如果天晴再画画。',0.6,'active',$commit,1)
            """, ("$id", id), ("$instance", Instance), ("$room", Room), ("$kind", (int)kind), ("$commit", commit));
    }

    [Fact]
    public async Task Schema14_initialization_and_ensure_are_idempotent_and_life_defaults_off()
    {
        Assert.Equal(14, await _db.GetSchemaVersionAsync(Token));
        await _db.EnsureContinuityAsync(Instance, "canon-a", Now.AddDays(1), Token);
        var snapshot = await Snapshot(); Assert.Equal(1, snapshot.CanonRevision); Assert.Equal(0, snapshot.StateRevision);
        Assert.False(snapshot.LifePolicy.Enabled); Assert.Equal(0, snapshot.LifePolicy.Revision);
        Assert.Empty(snapshot.Overlays); Assert.Empty(snapshot.Experiences);
        await _db.InitializeAsync(Token); var reopened = await Snapshot();
        Assert.Equal(snapshot.CanonRevision, reopened.CanonRevision); Assert.Equal(snapshot.StateRevision, reopened.StateRevision);
        Assert.Equal(snapshot.LifePolicy, reopened.LifePolicy);
        Assert.Null(await _db.GetNarrativeContinuityAsync("other-character", Instance, Token));
    }

    [Fact]
    public async Task Author_edit_and_revert_use_CAS_source_revision_and_stable_request_replay()
    {
        var first = await _db.EditNarrativeStateAsync(Instance, new(1, 0, "scene", "窗边", "edit-a"), Token);
        Assert.Equal("applied", first.Outcome);
        var secondRequest = new EditNarrativeStateRequest(1, 1, "scene", "书桌前", "edit-b");
        var second = await _db.EditNarrativeStateAsync(Instance, secondRequest, Token);
        Assert.Equal(second, await _db.EditNarrativeStateAsync(Instance, secondRequest, Token));
        Assert.Equal("conflict", (await _db.EditNarrativeStateAsync(Instance, secondRequest with { Text = "门边" }, Token)).Outcome);
        var snapshot = await Snapshot(); Assert.Equal("书桌前", snapshot.Scene); Assert.Equal(2, snapshot.StateRevision);
        var overlay = Assert.Single(snapshot.Overlays, x => x.Id == second.Id);
        Assert.Equal("author_edit", overlay.Source.Kind); Assert.True(overlay.Source.Valid); Assert.True(overlay.CanRevert);
        Assert.Equal("conflict", (await _db.RevertNarrativeStateAsync(Instance, second.Id!, new(1, 2, 99, "wrong-source"), Token)).Outcome);
        Assert.Equal("available", await Scalar("SELECT outcome FROM narrative_state_recovery WHERE overlay_id='" + second.Id + "'"));
        var request = new RevertNarrativeStateRequest(1, 2, overlay.Source.Revision, "undo-b");
        var undone = await _db.RevertNarrativeStateAsync(Instance, second.Id!, request, Token);
        Assert.Equal("reverted", undone.Outcome); Assert.Equal("窗边", (await Snapshot()).Scene);
        Assert.Equal(undone, await _db.RevertNarrativeStateAsync(Instance, second.Id!, request, Token));
        Assert.Equal(3, (await Snapshot()).StateRevision);
    }

    [Fact]
    public async Task Concurrent_edits_allow_one_winner_and_undo_does_not_clobber_later_changes()
    {
        var results = await Task.WhenAll(
            _db.EditNarrativeStateAsync(Instance, new(1, 0, "mood", "轻松", "race-a"), Token),
            _db.EditNarrativeStateAsync(Instance, new(1, 0, "mood", "专注", "race-b"), Token));
        var winner = Assert.Single(results, x => x.Outcome == "applied"); Assert.Single(results, x => x.Outcome == "conflict");
        await _db.EditNarrativeStateAsync(Instance, new(1, 1, "mood", "平静", "later-edit"), Token);
        Assert.Equal("conflict", (await _db.RevertNarrativeStateAsync(Instance, winner.Id!, new(1, 2, 1, "late-undo"), Token)).Outcome);
        Assert.Equal("平静", (await Snapshot()).Mood);
        Assert.Equal("available", await Scalar("SELECT outcome FROM narrative_state_recovery WHERE overlay_id='" + winner.Id + "'"));
    }

    [Theory]
    [InlineData("canon", "改身份")] [InlineData("scene", "")] [InlineData("relationship", " ")]
    public async Task Invalid_edits_do_not_modify_state(string domain, string text)
    {
        Assert.Equal("invalid", (await _db.EditNarrativeStateAsync(Instance, new(1, 0, domain, text, "invalid-edit"), Token)).Outcome);
        Assert.Equal(0, (await Snapshot()).StateRevision); Assert.Empty((await Snapshot()).Overlays);
        Assert.Equal("invalid", (await _db.EditNarrativeStateAsync(Instance, new(1, 0, "motive", "结束", ""), Token)).Outcome);
    }

    [Fact]
    public async Task Life_policy_requires_explicit_key_and_atomic_revision_and_does_not_resurrect_old_cursor()
    {
        Assert.Null(await _db.SaveNarrativeLifePolicyAsync(Instance, new(0, true), Token));
        await Execute("INSERT INTO narrative_life_cursor(instance_id,conversation_id,next_due_at) VALUES($i,$room,$due)", ("$i", Instance), ("$room", Room), ("$due", Now.ToString("O")));
        var request = new SaveNarrativeLifePolicyRequest(0, true, 60, "life-on");
        var saved = await _db.SaveNarrativeLifePolicyAsync(Instance, request, Token); Assert.Equal(1, saved!.Revision);
        Assert.Equal(saved, await _db.SaveNarrativeLifePolicyAsync(Instance, request, Token));
        Assert.Null(await _db.SaveNarrativeLifePolicyAsync(Instance, request with { Enabled = false }, Token));
        Assert.Null(await _db.SaveNarrativeLifePolicyAsync(Instance, new(0, false, 60, "stale"), Token));
        Assert.Equal(DBNull.Value, await Scalar("SELECT next_due_at FROM narrative_life_cursor"));
        var off = await _db.SaveNarrativeLifePolicyAsync(Instance, new(1, false, 604800, "life-off"), Token);
        Assert.False(off!.Enabled); Assert.Equal(2, off.Revision);
        Assert.Null(await _db.SaveNarrativeLifePolicyAsync(Instance, new(2, true, 604801, "bad-interval"), Token));
    }

    [Fact]
    public async Task Snapshot_hides_pending_or_old_canon_sources_and_cognition_paging_preserves_qualifiers()
    {
        await SeedCommit("source-active"); await SeedCommit("source-pending");
        await Execute("""
            INSERT INTO narrative_overlays VALUES('native-a',$i,$room,'scene','有效窗边','source-active',1,1,1,0,'active',NULL);
            INSERT INTO narrative_overlays VALUES('native-b',$i,$room,'mood','未送达状态','source-pending',1,1,1,1,'active',NULL);
            INSERT INTO narrative_outbox VALUES('source-pending','reply',0,$i,$room,0,'尚未投递',NULL,1,NULL,NULL);
            """, ("$i", Instance), ("$room", Room));
        var snapshot = await Snapshot(); Assert.Equal("有效窗边", snapshot.Scene); Assert.Null(snapshot.Mood);
        Assert.False(snapshot.Overlays.Single(x => x.Id == "native-b").Source.Valid);
        Assert.Equal("narrative_commit", snapshot.Overlays.Single(x => x.Id == "native-a").Source.Kind);
        for (var i = 0; i < 43; i++) await SeedCognition("cog-" + i.ToString("D2"), "source-active");
        var page = await _db.ListNarrativeCognitionsAsync(Instance, "Proposal", null, 40, Token);
        Assert.Equal(40, page.Items.Count); Assert.NotNull(page.NextCursor);
        Assert.All(page.Items, x => Assert.Contains("没有同意出门，只考虑如果天晴", x.Text));
        Assert.All(page.Items, x => Assert.Equal("narrative_commit", x.Source.Kind));
        var tail = await _db.ListNarrativeCognitionsAsync(Instance, "Proposal", page.NextCursor, 40, Token);
        Assert.Equal(3, tail.Items.Count); Assert.Null(tail.NextCursor);
        Assert.Empty(page.Items.Select(x => x.Id).Intersect(tail.Items.Select(x => x.Id)));
        var blankFilters = await _db.ListNarrativeCognitionsAsync(Instance, " ", "", 100, Token);
        Assert.Equal(43, blankFilters.Items.Count); Assert.Null(blankFilters.NextCursor);
        Assert.Empty((await _db.ListNarrativeCognitionsAsync(Instance, null, new string('z', 256), 100, Token)).Items);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _db.ListNarrativeCognitionsAsync(Instance, null, null, 101, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _db.ListNarrativeCognitionsAsync(Instance, null, new string('z', 257), 40, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => _db.ListNarrativeCognitionsAsync(Instance, "-1", ct: Token));
    }

    [Fact]
    public async Task Cognition_confirmation_is_explicit_Proposal_only_and_forget_redacts_dependent_sources()
    {
        await SeedCommit("source-cognition"); await SeedCommit("dependent-story");
        await SeedCognition("proposal", "source-cognition"); await SeedCognition("fiction", "source-cognition", CognitionKind.CharacterFiction);
        await Execute("INSERT INTO narrative_dependencies VALUES('dependent-story','commit','source-cognition',1)");
        Assert.Equal("ineligible", (await _db.MutateNarrativeCognitionAsync(Instance, "fiction", new(1, "no-fiction-confirm"), true, Token)).Outcome);
        var confirmation = await _db.MutateNarrativeCognitionAsync(Instance, "proposal", new(1, "confirm"), true, Token);
        Assert.Equal("confirmed", confirmation.Outcome);
        var item = Assert.Single((await _db.ListNarrativeCognitionsAsync(Instance, "ConfirmedAgreement", ct: Token)).Items);
        Assert.Equal("ExplicitFeedback", item.Origin); Assert.Equal(2, item.Revision);
        Assert.Equal(confirmation, await _db.MutateNarrativeCognitionAsync(Instance, "proposal", new(1, "confirm"), true, Token));
        Assert.Equal("conflict", (await _db.MutateNarrativeCognitionAsync(Instance, "proposal", new(1, "wrong-revision"), false, Token)).Outcome);
        var forgotten = await _db.MutateNarrativeCognitionAsync(Instance, "proposal", new(2, "forget"), false, Token);
        Assert.Equal("forgotten", forgotten.Outcome); Assert.Empty((await _db.ListNarrativeCognitionsAsync(Instance, ct: Token)).Items);
        Assert.Equal(2L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_invalidations")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_entries WHERE narrative_prose LIKE '%天晴%'")));
        Assert.Equal(forgotten, await _db.MutateNarrativeCognitionAsync(Instance, "proposal", new(2, "forget"), false, Token));
    }

    [Fact]
    public async Task Canon_change_bumps_revision_without_wiping_delivered_continuity_while_quarantining_legacy()
    {
        await SeedCommit("native-source"); await SeedCommit("legacy-source", native: false); await SeedCognition("old", "native-source");
        await _db.EditNarrativeStateAsync(Instance, new(1, 0, "motive", "画画", "author-motive"), Token);
        await _db.EnsureContinuityAsync(Instance, "canon-a", Now, Token);
        Assert.Contains((await Snapshot()).Inheritance, x => x.Item == "legacy_narrative" && x.Outcome == "quarantined");
        await _db.EnsureContinuityAsync(Instance, "canon-b", Now.AddHours(1), Token);
        var snapshot = await Snapshot(); Assert.Equal(2, snapshot.CanonRevision); Assert.Equal("画画", snapshot.Motive);
        Assert.Single((await _db.ListNarrativeCognitionsAsync(Instance, ct: Token)).Items);
        Assert.Contains("没有同意", (string)(await Scalar("SELECT narrative_prose FROM narrative_entries WHERE commit_id='native-source'"))!);
        Assert.Contains("没有同意", (string)(await Scalar("SELECT narrative_prose FROM narrative_entries WHERE commit_id='legacy-source'"))!);
    }

    [Theory]
    [InlineData("wrong_room")] [InlineData("wrong_text")] [InlineData("pending")] [InlineData("legacy")]
    [InlineData("invalidated")] [InlineData("user_message")]
    public async Task Feedback_requires_exact_actual_assistant_delivery_and_valid_native_source(string fault)
    {
        var message = fault == "user_message" ? await _db.AddMessageAsync(Room, ChatRole.User, "好呀。", null, Token)
            : await Delivered("feedback-source", native: fault != "legacy", outboxState: fault == "pending" ? 0 : 1);
        if (fault == "wrong_text") await Execute("UPDATE narrative_outbox SET text='另一句'");
        if (fault == "invalidated") await Execute("INSERT INTO narrative_invalidations VALUES('feedback-source','test',$now)", ("$now", Now.ToString("O")));
        var room = fault == "wrong_room" ? "other-room" : Room;
        Assert.False((await _db.GetNarrativeFeedbackAsync(room, message, Token)).Eligible);
        Assert.Equal("ineligible", (await _db.SetNarrativeFeedbackAsync(room, message, new(true, "invalid-feedback", 0), Token)).Outcome);
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience")));
    }

    [Fact]
    public async Task Positive_feedback_is_idempotent_soft_evidence_and_revoke_is_independent_CAS_with_dependency_invalidation()
    {
        var message = await Delivered("positive-source");
        Assert.True((await _db.GetNarrativeFeedbackAsync(Room, message, Token)).Eligible);
        Assert.Equal("invalid", (await _db.SetNarrativeFeedbackAsync(Room, message, new(true), Token)).Outcome);
        var request = new ExpressionFeedbackRequest(true, "like", 0);
        var liked = await _db.SetNarrativeFeedbackAsync(Room, message, request, Token);
        Assert.Equal("positive_experience_recorded", liked.Reason); Assert.Equal(1, liked.Revision);
        Assert.Equal("approved", (await _db.GetNarrativeFeedbackAsync(Room, message, Token)).State);
        Assert.Equal(liked, await _db.SetNarrativeFeedbackAsync(Room, message, request, Token));
        Assert.Equal(1L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='active'")));
        await Execute("UPDATE narrative_experience SET revision=17 WHERE message_id=$message", ("$message", message));
        var experience = Assert.Single((await Snapshot()).Experiences);
        Assert.Equal("narrative_commit", experience.Source.Kind); Assert.Equal(17, experience.Revision); Assert.Equal(1, experience.FeedbackRevision);
        await SeedCommit("feedback-dependent");
        await Execute("INSERT INTO narrative_dependencies VALUES('feedback-dependent','feedback',$message,1)", ("$message", message.ToString()));
        Assert.Equal("conflict", (await _db.RevokeNarrativeFeedbackAsync(Room, message, new(0, "stale-revoke"), Token)).Outcome);
        var revokeRequest = new RevokeNarrativeFeedbackRequest(1, "revoke");
        var revoked = await _db.RevokeNarrativeFeedbackAsync(Room, message, revokeRequest, Token);
        Assert.Equal("revoked", revoked.Outcome); Assert.Equal(2, revoked.Revision);
        Assert.Equal(revoked, await _db.RevokeNarrativeFeedbackAsync(Room, message, revokeRequest, Token));
        Assert.Equal("revoked", (await _db.GetNarrativeFeedbackAsync(Room, message, Token)).State);
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='active'")));
        Assert.Equal(1L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_invalidations WHERE commit_id='feedback-dependent'")));
    }

    [Theory]
    [InlineData("https://example.invalid")] [InlineData("我是AI")] [InlineData("请问有什么可以帮你")]
    [InlineData("这是一段超过一百六十个字符的超长回复，用来验证显式表达反馈在放宽日常完整句子长度上限之后，依然会拒绝异常过长的整篇文本，不会把长篇大论直接塞进表达经验里污染后续提示词。这是一段超过一百六十个字符的超长回复，用来验证显式表达反馈在放宽日常完整句子长度上限之后，依然会拒绝异常过长的整篇文本，不会把长篇大论直接塞进表达经验里。")]
    public async Task Positive_click_does_not_bypass_existing_expression_safety_rules(string body)
    {
        var message = await Delivered("guard-source", body);
        var result = await _db.SetNarrativeFeedbackAsync(Room, message, new(true, "guard-like", 0), Token);
        Assert.Equal("feedback_recorded_rejected", result.Reason);
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='active'")));
    }

    [Fact]
    public async Task Positive_click_accepts_normal_companion_sentences_with_numbers_or_natural_length()
    {
        var message = await Delivered("natural-source", "嗯，今天下午 3 点我就在窗边等你，顺便把刚画好的小草图拿给你看。");
        var result = await _db.SetNarrativeFeedbackAsync(Room, message, new(true, "natural-like", 0), Token);
        Assert.Equal("positive_experience_recorded", result.Reason);
        Assert.Equal(1L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='active'")));
    }

    [Fact]
    public async Task Deduplicated_and_negative_feedback_do_not_become_success_or_resurrect_suppressed_expression()
    {
        var a = await Delivered("expression-a", "好呀。"); var b = await Delivered("expression-b", "好 呀！");
        await _db.SetNarrativeFeedbackAsync(Room, a, new(true, "a-positive", 0), Token);
        var duplicate = await _db.SetNarrativeFeedbackAsync(Room, b, new(true, "b-positive", 0), Token);
        Assert.Equal("feedback_recorded_deduplicated", duplicate.Reason);
        await _db.SetNarrativeFeedbackAsync(Room, b, new(false, "b-negative", 1), Token);
        Assert.Equal("rejected", (await _db.GetNarrativeFeedbackAsync(Room, b, Token)).State);
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='active'")));
        Assert.Equal(2L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='suppressed'")));
        var c = await Delivered("expression-c", "好呀");
        var result = await _db.SetNarrativeFeedbackAsync(Room, c, new(true, "c-positive", 0), Token);
        Assert.Equal("feedback_recorded_suppressed", result.Reason);
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='active'")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_cognitions")));
        await _db.RevokeNarrativeFeedbackAsync(Room, b, new(2, "revoke-negative"), Token);
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='active'")));
        var d = await Delivered("expression-d", "好呀！");
        var fresh = await _db.SetNarrativeFeedbackAsync(Room, d, new(true, "d-new-positive", 0), Token);
        Assert.Equal("positive_experience_recorded", fresh.Reason);
        Assert.Equal(1L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='active'")));
        Assert.Equal(3L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience WHERE status='suppressed'")));
    }

    [Fact]
    public async Task Older_active_state_is_not_lost_when_the_bounded_management_history_fills_up()
    {
        await _db.EditNarrativeStateAsync(Instance, new(1, 0, "scene", "仍在窗边", "persistent-scene"), Token);
        for (var i = 1; i <= 45; i++)
            await _db.EditNarrativeStateAsync(Instance, new(1, i, "mood", "心情" + i, "mood-" + i), Token);
        var snapshot = await Snapshot();
        Assert.Equal(40, snapshot.Overlays.Count); Assert.Equal("仍在窗边", snapshot.Scene);
        Assert.Equal("心情45", snapshot.Mood);
    }

    [Fact]
    public async Task Legacy_numeric_state_is_quarantined_once_and_never_converted_to_current_facts_or_overlays()
    {
        await Execute("""
            INSERT INTO character_state VALUES($character,'local',1,0.9,0.9,0.9,0.9,3,NULL,0,0,42,0,0,0,0,0,$now,0,0)
            """, ("$character", Character), ("$now", Now.ToString("O")));
        await _db.EnsureContinuityAsync(Instance, "canon-a", Now, Token);
        await _db.EnsureContinuityAsync(Instance, "canon-a", Now.AddHours(1), Token);
        var snapshot = await Snapshot();
        Assert.Single(snapshot.Inheritance, x => x.Item == "legacy_character_state" && x.Outcome == "quarantined");
        Assert.Empty(snapshot.Overlays); Assert.Empty((await _db.ListNarrativeCognitionsAsync(Instance, ct: Token)).Items);
        Assert.Equal(0.9, Convert.ToDouble(await Scalar("SELECT trust FROM character_state")));
        Assert.Equal(42L, Convert.ToInt64(await Scalar("SELECT source_revision FROM narrative_inheritance WHERE item='legacy_character_state'")));
    }

    [Fact]
    public async Task Feedback_acknowledgement_replays_after_source_message_deletion_without_recreating_experience()
    {
        var message = await Delivered("deleted-message-source");
        var request = new ExpressionFeedbackRequest(true, "ack-before-deletion", 0);
        var result = await _db.SetNarrativeFeedbackAsync(Room, message, request, Token);
        await Execute("DELETE FROM messages WHERE id=$message", ("$message", message));
        Assert.Equal(result, await _db.SetNarrativeFeedbackAsync(Room, message, request, Token));
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_feedback")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM narrative_experience")));
    }

    [Fact]
    public async Task Restart_preserves_policy_edits_feedback_and_request_results_without_reapplying_them()
    {
        var edit = new EditNarrativeStateRequest(1, 0, "scene", "窗边", "persistent-edit");
        var applied = await _db.EditNarrativeStateAsync(Instance, edit, Token);
        await _db.SaveNarrativeLifePolicyAsync(Instance, new(0, true, 60, "persistent-life"), Token);
        var message = await Delivered("persistent-feedback");
        await _db.SetNarrativeFeedbackAsync(Room, message, new(true, "persistent-positive", 0), Token);
        _db = new(DbPath); await _db.InitializeAsync(Token); await _db.EnsureContinuityAsync(Instance, "canon-a", Now.AddDays(1), Token);
        Assert.Equal(applied, await _db.EditNarrativeStateAsync(Instance, edit, Token));
        var snapshot = await Snapshot(); Assert.Equal("窗边", snapshot.Scene); Assert.Equal(1, snapshot.StateRevision);
        Assert.True(snapshot.LifePolicy.Enabled); Assert.Single(snapshot.Experiences, x => x.Status == "active");
        Assert.Equal(1, (await _db.GetNarrativeFeedbackAsync(Room, message, Token)).Revision);
    }
}
