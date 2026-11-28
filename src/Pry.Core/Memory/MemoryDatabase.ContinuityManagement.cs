using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pry.Contracts;
using Pry.Core.Expression;
using Pry.Core.Narrative;
using Pry.Core.Narrative.StateAndLearning;

namespace Pry.Core.Memory;

public sealed partial class MemoryDatabase
{
    public async Task EnsureContinuityAsync(string instanceId, string canonHash, DateTimeOffset now,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(canonHash))
            throw new ArgumentException("Continuity requires a host instance and Canon hash.");
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        if (Convert.ToInt64(await CScalar(connection, tx, "SELECT COUNT(*) FROM character_instance WHERE instance_id=$i", ct, ("$i", instanceId))) != 1)
            throw new ArgumentException("Unknown continuity instance.", nameof(instanceId));
        await CExecute(connection, tx, """
            INSERT OR IGNORE INTO narrative_continuity_state(instance_id,canon_hash,updated_at) VALUES($i,$hash,$now);
            INSERT OR IGNORE INTO narrative_life_policy(instance_id) VALUES($i);
            INSERT OR IGNORE INTO narrative_inheritance(instance_id,item,outcome,reason,source_revision)
              SELECT $i,'legacy_character_state','quarantined','legacy_state_without_source',MAX(s.state_version)
              FROM character_state s JOIN character_instance ci ON ci.character_id=s.character_id
              WHERE ci.instance_id=$i HAVING COUNT(*)>0;
            INSERT OR IGNORE INTO narrative_inheritance(instance_id,item,outcome,reason,source_revision)
              SELECT $i,'legacy_narrative','quarantined','legacy_source_without_canon',MAX(e.expected_story_version)+1
              FROM narrative_entries e WHERE e.instance_id=$i
                AND NOT EXISTS(SELECT 1 FROM narrative_commit_state cs WHERE cs.commit_id=e.commit_id) HAVING COUNT(*)>0;
            """, ct, ("$i", instanceId), ("$hash", canonHash), ("$now", now.ToUniversalTime().ToString("O")));
        var state = (await CState(connection, tx, instanceId, ct))!;
        if (state.Hash != canonHash)
        {
            // Updating the character card bumps canon_revision so any stale in-flight turn is fenced,
            // while already-committed history, overlays, cognitions and intents survive intact.
            await CExecute(connection, tx, """
                UPDATE narrative_continuity_state SET canon_hash=$hash,canon_revision=canon_revision+1,
                  state_revision=state_revision+1,updated_at=$now WHERE instance_id=$i;
                UPDATE narrative_commit_state SET canon_revision=$canon
                  WHERE instance_id=$i AND canon_revision<$canon
                    AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=narrative_commit_state.commit_id AND o.state=0)
                    AND NOT EXISTS(SELECT 1 FROM narrative_invalidations x WHERE x.commit_id=narrative_commit_state.commit_id);
                UPDATE narrative_overlays SET base_canon_revision=$canon
                  WHERE instance_id=$i AND base_canon_revision<$canon AND status='active';
                """, ct, ("$i", instanceId), ("$hash", canonHash), ("$canon", state.Canon + 1),
                ("$now", now.ToUniversalTime().ToString("O")));
        }
        await tx.CommitAsync(ct);
    }

    public async Task<NarrativeContinuityResponse?> GetNarrativeContinuityAsync(string characterId, string instanceId,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var state = await CState(connection, tx, instanceId, ct);
        if (state is null || state.Character != characterId) return null;
        var rows = new List<COverlay>();
        await using (var command = CCommand(connection, tx, """
            SELECT id,domain,text,status,revision,applied_state_revision,source_commit_id,source_revision,
              base_canon_revision,conversation_id,previous_id FROM narrative_overlays WHERE instance_id=$i
            ORDER BY (status='active') DESC,applied_state_revision DESC,id DESC LIMIT 40
            """, ("$i", instanceId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rows.Add(CReadOverlay(reader));
        var overlays = new List<NarrativeOverlayResponse>();
        foreach (var row in rows)
        {
            var source = await CSource(connection, tx, instanceId, row.Commit, row.SourceRevision, row.Id, row.Canon == state.Canon, ct);
            var canRevert = row.Status == "active" && source.Valid && row.Canon == state.Canon
                && Convert.ToInt64(await CScalar(connection, tx, """
                    SELECT COUNT(*) FROM narrative_state_recovery WHERE overlay_id=$id AND instance_id=$i
                      AND outcome='available' AND expected_state_revision=$state AND expected_source_revision=$source
                    """, ct, ("$id", row.Id), ("$i", instanceId), ("$state", state.State), ("$source", row.SourceRevision))) == 1;
            overlays.Add(new(row.Id, row.Domain, row.Text, row.Status, row.Revision, row.Applied, source, canRevert));
        }
        var experienceRows = new List<(long Message, string Body, string Status, long Revision, string Commit, long FeedbackRevision)>();
        await using (var command = CCommand(connection, tx, """
            SELECT message_id,body,status,revision,source_commit_id,feedback_revision FROM narrative_experience
            WHERE instance_id=$i ORDER BY (status='active') DESC,message_id DESC LIMIT 40
            """, ("$i", instanceId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) experienceRows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetInt64(5)));
        var experiences = new List<NarrativeExperienceResponse>();
        foreach (var row in experienceRows)
        {
            var source = await CSource(connection, tx, instanceId, row.Commit, null, "", true, ct);
            experiences.Add(new(row.Message, row.Body, row.Status, row.Revision, source) { FeedbackRevision = row.FeedbackRevision });
        }
        var inheritance = new List<NarrativeInheritanceResponse>();
        await using (var command = CCommand(connection, tx, "SELECT item,outcome,reason FROM narrative_inheritance WHERE instance_id=$i ORDER BY item LIMIT 40", ("$i", instanceId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) inheritance.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        var policy = await CPolicy(connection, tx, instanceId, ct);
        NarrativeLifeStatusResponse life = new("idle", "no_motive", null, null, 0);
        var pending = Convert.ToInt32(await CScalar(connection, tx, "SELECT COUNT(*) FROM narrative_intents WHERE instance_id=$i AND status=0", ct, ("$i", instanceId)));
        await using (var command = CCommand(connection, tx, "SELECT state,reason,last_advanced_at,next_due_at FROM narrative_life_cursor WHERE instance_id=$i", ("$i", instanceId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) life = new(reader.GetString(0), reader.GetString(1), CTime(reader, 2), CTime(reader, 3), pending);
        else life = life with { PendingIntents = pending };
        string? Effective(string domain) => overlays.FirstOrDefault(x => x.Domain == domain && x.Status == "active" && x.Source.Valid)?.Text;
        await tx.CommitAsync(ct);
        return new(characterId, instanceId, state.Canon, state.State, Effective("scene"), Effective("mood"), Effective("motive"),
            overlays, experiences, inheritance, policy, life);
    }

    public async Task<NarrativeCognitionPageResponse> ListNarrativeCognitionsAsync(string instanceId, string? kind = null,
        string? cursor = null, int limit = 40, CancellationToken ct = default)
    {
        kind = string.IsNullOrWhiteSpace(kind) ? null : kind;
        cursor = string.IsNullOrWhiteSpace(cursor) ? null : cursor;
        if (limit is < 1 or > 100 || (cursor?.Length ?? 0) > 256) throw new ArgumentOutOfRangeException(nameof(limit));
        CognitionKind? filter = null;
        if (kind is not null)
        {
            if (!Enum.TryParse<CognitionKind>(kind, out var parsed) || !Enum.IsDefined(parsed) || parsed.ToString() != kind)
                throw new ArgumentException("Unknown cognition kind.", nameof(kind));
            filter = parsed;
        }
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var rows = new List<(string Id, int Kind, int Origin, string Text, string Quote, string Status, long Revision, double Confidence, string Commit, long SourceRevision)>();
        await using (var command = CCommand(connection, tx, """
            SELECT id,kind,origin,claim,source_quote,status,revision,confidence,source_commit_id,source_revision FROM narrative_cognitions
            WHERE instance_id=$i AND ($kind IS NULL OR kind=$kind) AND ($cursor IS NULL OR id>$cursor)
            ORDER BY id LIMIT $limit
            """, ("$i", instanceId), ("$kind", filter.HasValue ? (int)filter.Value : null), ("$cursor", cursor), ("$limit", limit + 1)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetDouble(7), reader.GetString(8), reader.GetInt64(9)));
        var items = new List<NarrativeCognitionResponse>();
        foreach (var row in rows.Take(limit))
            items.Add(new(row.Id, ((CognitionKind)row.Kind).ToString(), ((CognitionOrigin)row.Origin).ToString(), row.Text + "\n原文：" + row.Quote, row.Status,
                row.Revision, row.Confidence, await CSource(connection, tx, instanceId, row.Commit, row.SourceRevision, "", true, ct)));
        await tx.CommitAsync(ct);
        return new(items, rows.Count > limit ? items[^1].Id : null);
    }

    public async Task<NarrativeLifePolicyResponse?> SaveNarrativeLifePolicyAsync(string instanceId,
        SaveNarrativeLifePolicyRequest request, CancellationToken ct = default, DateTimeOffset? now = null)
    {
        if (!CKey(request.IdempotencyKey) || request.ExpectedRevision < 0 || request.SceneIntervalSeconds is < 60 or > 604800) return null;
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        const string action = "life_policy";
        var hash = CHash(action, request);
        var replay = await CReplay(connection, tx, instanceId, request.IdempotencyKey!, action, hash, ct);
        if (replay.Found) return replay.Conflict ? null : JsonSerializer.Deserialize<NarrativeLifePolicyResponse?>(replay.Json!);
        NarrativeLifePolicyResponse? result = null;
        if (await CState(connection, tx, instanceId, ct) is not null)
        {
            await using var command = CCommand(connection, tx, """
                UPDATE narrative_life_policy SET revision=revision+1,enabled=$enabled,interval_seconds=$seconds
                WHERE instance_id=$i AND revision=$revision RETURNING revision
                """, ("$i", instanceId), ("$enabled", request.Enabled ? 1 : 0), ("$seconds", request.SceneIntervalSeconds), ("$revision", request.ExpectedRevision));
            var revision = await command.ExecuteScalarAsync(ct);
            if (revision is not null)
            {
                result = new(Convert.ToInt64(revision), request.Enabled, request.SceneIntervalSeconds);
                await CExecute(connection, tx, """
                    UPDATE narrative_life_cursor SET next_due_at=NULL,state=$state,reason='policy_changed' WHERE instance_id=$i;
                    UPDATE narrative_life_cursor SET next_due_at=$next
                      WHERE instance_id=$i AND $enabled=1 AND EXISTS(
                        SELECT 1 FROM narrative_entries e JOIN narrative_commit_state c ON c.commit_id=e.commit_id
                        JOIN narrative_continuity_state s ON s.instance_id=c.instance_id
                        WHERE e.commit_id=narrative_life_cursor.source_commit_id AND c.canon_revision=s.canon_revision
                          AND NOT EXISTS(SELECT 1 FROM narrative_invalidations x WHERE x.commit_id=e.commit_id)
                          AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=e.commit_id AND o.state<>1))
                        AND EXISTS(SELECT 1 FROM narrative_overlays o JOIN narrative_continuity_state s ON s.instance_id=o.instance_id
                          WHERE o.instance_id=$i AND o.domain='motive' AND o.status='active' AND o.text<>'' AND o.base_canon_revision=s.canon_revision);
                    """, ct, ("$i", instanceId), ("$state", request.Enabled ? "idle" : "disabled"),
                    ("$enabled", request.Enabled ? 1 : 0), ("$next", (now ?? DateTimeOffset.UtcNow).AddSeconds(request.SceneIntervalSeconds).ToString("O")));
            }
        }
        await CRemember(connection, tx, instanceId, request.IdempotencyKey!, action, hash, result, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task<NarrativeMutationResponse> EditNarrativeStateAsync(string instanceId, EditNarrativeStateRequest request,
        CancellationToken ct = default) => CMutate(instanceId, request.IdempotencyKey, "state_edit", request, async (connection, tx) =>
    {
        if (!NarrativeStateDomains.IsKnown(request.Domain) || request.Text is null || request.Text.Length > 320
            || (string.IsNullOrWhiteSpace(request.Text) && !(request.Domain == "motive" && request.Text.Length == 0)))
            return new("invalid", "invalid_state_change", 0, null);
        var state = await CState(connection, tx, instanceId, ct);
        if (state is null) return new("not_found", "instance_not_found", 0, null);
        if (state.Canon != request.ExpectedCanonRevision || state.State != request.ExpectedStateRevision)
            return new("conflict", "state_version_changed", state.State, null);
        var previous = await CScalar(connection, tx, """
            SELECT id FROM narrative_overlays WHERE instance_id=$i AND domain=$domain AND status='active'
              AND base_canon_revision=$canon ORDER BY applied_state_revision DESC,id DESC LIMIT 1
            """, ct, ("$i", instanceId), ("$domain", request.Domain), ("$canon", state.Canon)) as string;
        await CExecute(connection, tx, """
            INSERT OR IGNORE INTO narrative_invalidations
              SELECT d.commit_id,'state_corrected',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies d
              JOIN narrative_overlays o ON o.id=d.source_id WHERE d.source_kind='overlay'
                AND o.instance_id=$i AND o.domain=$domain AND o.status='active';
            """, ct, ("$i", instanceId), ("$domain", request.Domain));
        state = (await CState(connection, tx, instanceId, ct))!;
        var id = "author-edit-" + Guid.NewGuid().ToString("N"); var revision = state.State + 1;
        await CExecute(connection, tx, """
            UPDATE narrative_overlays SET status='superseded',revision=revision+1
              WHERE instance_id=$i AND domain=$domain AND status IN('active','pending');
            INSERT INTO narrative_overlays(id,instance_id,domain,text,source_revision,base_canon_revision,
              applied_state_revision,status,previous_id) VALUES($id,$i,$domain,$text,1,$canon,$state,'active',$previous);
            INSERT INTO narrative_state_recovery(overlay_id,instance_id,expected_state_revision,expected_source_revision,before_overlay_id)
              VALUES($id,$i,$state,1,$previous);
            UPDATE narrative_continuity_state SET state_revision=MAX(state_revision,$state),updated_at=$now WHERE instance_id=$i;
            """, ct, ("$i", instanceId), ("$domain", request.Domain), ("$id", id), ("$text", request.Text),
            ("$canon", state.Canon), ("$state", revision), ("$previous", previous), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        return new("applied", "author_state_applied", revision, id);
    }, ct);

    public Task<NarrativeMutationResponse> RevertNarrativeStateAsync(string instanceId, string overlayId,
        RevertNarrativeStateRequest request, CancellationToken ct = default) =>
        CMutate(instanceId, request.IdempotencyKey, "state_revert", new { overlayId, request }, async (connection, tx) =>
    {
        var state = await CState(connection, tx, instanceId, ct);
        if (state is null) return new("not_found", "instance_not_found", 0, overlayId);
        var row = await COverlayById(connection, tx, instanceId, overlayId, ct);
        if (row is null) return new("not_found", "overlay_not_found", state.State, overlayId);
        var source = await CSource(connection, tx, instanceId, row.Commit, row.SourceRevision, row.Id, row.Canon == state.Canon, ct);
        var recovery = Convert.ToInt64(await CScalar(connection, tx, """
            SELECT COUNT(*) FROM narrative_state_recovery WHERE overlay_id=$id AND instance_id=$i AND outcome='available'
              AND expected_state_revision=$state AND expected_source_revision=$source
            """, ct, ("$id", overlayId), ("$i", instanceId), ("$state", state.State), ("$source", request.ExpectedSourceRevision))) == 1;
        if (state.Canon != request.ExpectedCanonRevision || state.State != request.ExpectedStateRevision
            || row.Status != "active" || !source.Valid || source.Revision != request.ExpectedSourceRevision || !recovery)
            return new("conflict", "revert_source_or_state_changed", state.State, overlayId);
        if (row.Previous is not null)
        {
            var previous = await COverlayById(connection, tx, instanceId, row.Previous, ct);
            if (previous is null || previous.Domain != row.Domain || previous.Canon != state.Canon
                || !(await CSource(connection, tx, instanceId, previous.Commit, previous.SourceRevision, previous.Id, true, ct)).Valid)
                return new("conflict", "revert_previous_source_changed", state.State, overlayId);
        }
        await CExecute(connection, tx, """
            INSERT OR IGNORE INTO narrative_invalidations
              SELECT commit_id,'state_reverted',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
              WHERE source_kind='overlay' AND source_id=$id;
            """, ct, ("$id", overlayId));
        state = (await CState(connection, tx, instanceId, ct))!;
        var nextState = state.State + 1;
        await CExecute(connection, tx, """
            UPDATE narrative_overlays SET status='reverted',revision=revision+1 WHERE id=$id AND instance_id=$i;
            UPDATE narrative_state_recovery SET outcome='reverted',reason='author_reverted' WHERE overlay_id=$id AND instance_id=$i;
            UPDATE narrative_overlays SET status='active',revision=revision+1,applied_state_revision=$state WHERE id=$previous AND instance_id=$i;
            UPDATE narrative_state_recovery SET expected_state_revision=$state WHERE overlay_id=$previous AND instance_id=$i AND outcome='available';
            UPDATE narrative_continuity_state SET state_revision=MAX(state_revision,$state),updated_at=$now WHERE instance_id=$i;
            """, ct, ("$i", instanceId), ("$id", overlayId), ("$previous", row.Previous), ("$state", nextState), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        return new("reverted", "state_reverted", nextState, overlayId);
    }, ct);

    public Task<NarrativeMutationResponse> MutateNarrativeCognitionAsync(string instanceId, string cognitionId,
        MutateNarrativeCognitionRequest request, bool confirm, CancellationToken ct = default) =>
        CMutate(instanceId, request.IdempotencyKey, confirm ? "cognition_confirm" : "cognition_forget",
            new { cognitionId, request }, async (connection, tx) =>
    {
        string commit; int kind; long revision, sourceRevision;
        await using (var command = CCommand(connection, tx, """
            SELECT source_commit_id,kind,revision,source_revision FROM narrative_cognitions WHERE id=$id AND instance_id=$i
            """, ("$id", cognitionId), ("$i", instanceId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return new("not_found", "cognition_not_found", 0, cognitionId);
            commit = reader.GetString(0); kind = reader.GetInt32(1); revision = reader.GetInt64(2); sourceRevision = reader.GetInt64(3);
        }
        if (revision != request.ExpectedRevision) return new("conflict", "cognition_version_changed", revision, cognitionId);
        if (confirm)
        {
            if (kind != (int)CognitionKind.Proposal) return new("ineligible", "only_proposal_can_be_confirmed", revision, cognitionId);
            if (!(await CSource(connection, tx, instanceId, commit, sourceRevision, "", true, ct)).Valid)
                return new("conflict", "cognition_source_changed", revision, cognitionId);
            await CExecute(connection, tx, """
                UPDATE narrative_cognitions SET kind=$kind,origin=$origin,revision=revision+1,confirmation_id=$confirmation
                WHERE id=$id AND instance_id=$i;
                """, ct, ("$kind", (int)CognitionKind.ConfirmedAgreement), ("$origin", (int)CognitionOrigin.ExplicitFeedback),
                ("$confirmation", "confirmation-" + Guid.NewGuid().ToString("N")), ("$id", cognitionId), ("$i", instanceId));
            return new("confirmed", "proposal_explicitly_confirmed", revision + 1, cognitionId);
        }
        await CExecute(connection, tx, """
            INSERT OR IGNORE INTO narrative_invalidations(commit_id,reason,created_at) VALUES($commit,'explicit_forget',$now)
            """, ct, ("$commit", commit), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        return new("forgotten", "source_forgotten", revision + 1, cognitionId);
    }, ct);

    public async Task<NarrativeFeedbackStateResponse> GetNarrativeFeedbackAsync(string room, long messageId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var evidence = await CFeedback(connection, tx, room, messageId, ct);
        return new(messageId, evidence?.Eligible == true, evidence?.Eligible == true ? "eligible" : "delivery_or_source_ineligible",
            evidence?.State ?? "none", evidence?.Revision ?? 0, evidence?.SourceRevision ?? 0);
    }

    public async Task<NarrativeMutationResponse> SetNarrativeFeedbackAsync(string room, long messageId,
        ExpressionFeedbackRequest request, CancellationToken ct = default)
    {
        if (!CKey(request.IdempotencyKey) || request.ExpectedRevision is null or < 0)
            return new("invalid", "feedback_key_and_revision_required", 0, messageId.ToString(CultureInfo.InvariantCulture));
        var replay = await CFeedbackReplay(request.IdempotencyKey!, "feedback_set", new { room, messageId, request }, ct);
        if (replay is not null) return replay;
        CFeedbackRow? bound;
        await using (var connection = await OpenAsync(ct))
        await using (var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct)) bound = await CFeedback(connection, tx, room, messageId, ct);
        if (bound is null) return new("ineligible", "delivery_or_source_ineligible", 0, messageId.ToString(CultureInfo.InvariantCulture));
        return await CMutate(bound.Instance, request.IdempotencyKey, "feedback_set", new { room, messageId, request }, async (connection, tx) =>
        {
            var row = await CFeedback(connection, tx, room, messageId, ct);
            if (row is null || !row.Eligible) return new("ineligible", "delivery_or_source_ineligible", row?.Revision ?? 0, messageId.ToString(CultureInfo.InvariantCulture));
            if (row.Revision != request.ExpectedRevision) return new("conflict", "feedback_version_changed", row.Revision, messageId.ToString(CultureInfo.InvariantCulture));
            var state = request.Approved ? "approved" : "rejected";
            if (row.State == state) return new("applied", "feedback_already_recorded", row.Revision, messageId.ToString(CultureInfo.InvariantCulture));
            var revision = row.Revision + 1;
            var same = new List<(long Id, string Status, string Feedback)>();
            var normalized = ExpressionGuard.Normalize(row.Body);
            await using (var command = CCommand(connection, tx, """
                SELECT x.message_id,x.body,x.status,COALESCE(f.state,'none') FROM narrative_experience x
                LEFT JOIN narrative_feedback f ON f.message_id=x.message_id
                WHERE x.instance_id=$i AND x.status IN('active','suppressed')
                """, ("$i", row.Instance)))
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    if (ExpressionGuard.Normalize(reader.GetString(1)) == normalized) same.Add((reader.GetInt64(0), reader.GetString(2), reader.GetString(3)));
            var rejected = string.IsNullOrWhiteSpace(normalized) || row.Body.Trim().Length > 160 || ExpressionGuard.IsCrude(row.Body)
                || ExpressionGuard.LooksLikeAssistance(row.Body) || ExpressionGuard.ClaimsIdentity(row.Body)
                || row.Body.Contains("http://", StringComparison.OrdinalIgnoreCase)
                || row.Body.Contains("https://", StringComparison.OrdinalIgnoreCase);
            var suppressed = same.Any(x => x.Status == "suppressed" && x.Feedback == "rejected");
            var duplicate = same.Any(x => x.Id != messageId && x.Status == "active");
            var admission = new DeliveryAttribution().Admit(new(messageId.ToString(CultureInfo.InvariantCulture), true,
                suppressed || !request.Approved, duplicate, rejected, true));
            var status = !request.Approved || suppressed ? "suppressed" : duplicate ? "deduplicated" : admission.Admitted ? "active" : "rejected";
            await CExecute(connection, tx, """
                INSERT INTO narrative_feedback(message_id,instance_id,source_commit_id,state,revision,idempotency_key)
                VALUES($message,$i,$commit,$state,$revision,$key) ON CONFLICT(message_id) DO UPDATE SET
                  state=excluded.state,revision=excluded.revision,idempotency_key=excluded.idempotency_key;
                INSERT INTO narrative_experience(message_id,instance_id,source_commit_id,body,status,revision,feedback_revision)
                VALUES($message,$i,$commit,$body,$status,1,$revision) ON CONFLICT(message_id) DO UPDATE SET
                  body=excluded.body,status=excluded.status,revision=narrative_experience.revision+1,feedback_revision=excluded.feedback_revision;
                """, ct, ("$message", messageId), ("$i", row.Instance), ("$commit", row.Commit), ("$state", state),
                ("$revision", revision), ("$key", request.IdempotencyKey), ("$body", row.Body), ("$status", status));
            var invalidatedFeedback = new HashSet<long>();
            if (!request.Approved || suppressed)
            {
                invalidatedFeedback.Add(messageId);
                foreach (var item in same)
                {
                    invalidatedFeedback.Add(item.Id);
                    await CExecute(connection, tx, "UPDATE narrative_experience SET status='suppressed',revision=revision+1 WHERE message_id=$message AND status<>'suppressed'", ct, ("$message", item.Id));
                }
            }
            foreach (var id in invalidatedFeedback) await CInvalidateFeedback(connection, tx, id, ct);
            return new("applied", status == "active" ? "positive_experience_recorded" : "feedback_recorded_" + status,
                Convert.ToInt64(await CScalar(connection, tx, "SELECT revision FROM narrative_feedback WHERE message_id=$message", ct, ("$message", messageId))),
                messageId.ToString(CultureInfo.InvariantCulture));
        }, ct);
    }

    public async Task<NarrativeMutationResponse> RevokeNarrativeFeedbackAsync(string room, long messageId,
        RevokeNarrativeFeedbackRequest request, CancellationToken ct = default)
    {
        if (!CKey(request.IdempotencyKey) || request.ExpectedRevision < 0)
            return new("invalid", "feedback_key_and_revision_required", 0, messageId.ToString(CultureInfo.InvariantCulture));
        var replay = await CFeedbackReplay(request.IdempotencyKey, "feedback_revoke", new { room, messageId, request }, ct);
        if (replay is not null) return replay;
        CFeedbackRow? bound;
        await using (var connection = await OpenAsync(ct))
        await using (var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct)) bound = await CFeedback(connection, tx, room, messageId, ct);
        if (bound is null) return new("ineligible", "delivery_or_source_ineligible", 0, messageId.ToString(CultureInfo.InvariantCulture));
        return await CMutate(bound.Instance, request.IdempotencyKey, "feedback_revoke", new { room, messageId, request }, async (connection, tx) =>
        {
            var row = await CFeedback(connection, tx, room, messageId, ct);
            if (row is null || !row.Eligible) return new("ineligible", "delivery_or_source_ineligible", row?.Revision ?? 0, messageId.ToString(CultureInfo.InvariantCulture));
            if (row.Revision != request.ExpectedRevision) return new("conflict", "feedback_version_changed", row.Revision, messageId.ToString(CultureInfo.InvariantCulture));
            if (row.State is "none" or "revoked") return new("revoked", "feedback_already_absent", row.Revision, messageId.ToString(CultureInfo.InvariantCulture));
            await CExecute(connection, tx, """
                UPDATE narrative_feedback SET state='revoked',revision=revision+1,idempotency_key=$key WHERE message_id=$message;
                UPDATE narrative_experience SET status=CASE WHEN status='suppressed' THEN 'suppressed' ELSE 'revoked' END,
                  revision=revision+1,feedback_revision=$revision WHERE message_id=$message;
                """, ct, ("$key", request.IdempotencyKey), ("$message", messageId), ("$revision", row.Revision + 1));
            await CInvalidateFeedback(connection, tx, messageId, ct);
            return new("revoked", "feedback_revoked", row.Revision + 1, messageId.ToString(CultureInfo.InvariantCulture));
        }, ct);
    }

    private sealed record CFeedbackRow(string Instance, string Commit, string Body, long SourceRevision, string State, long Revision, bool Eligible);
    private static async Task<CFeedbackRow?> CFeedback(SqliteConnection connection, SqliteTransaction tx, string room, long messageId, CancellationToken ct)
    {
        var rows = new List<CFeedbackRow>();
        await using (var command = CCommand(connection, tx, """
            SELECT e.instance_id,e.commit_id,m.content,e.expected_story_version+1,COALESCE(f.state,'none'),COALESCE(f.revision,0),
              o.state=1 AND o.delivered_message_id=m.id AND o.text=m.content
            FROM messages m JOIN narrative_outbox o ON o.delivered_message_id=m.id AND o.conversation_id=m.conversation_id
            JOIN narrative_entries e ON e.commit_id=o.commit_id AND e.conversation_id=m.conversation_id
            LEFT JOIN narrative_feedback f ON f.message_id=m.id
            WHERE m.id=$message AND m.conversation_id=$room AND m.role='assistant' LIMIT 2
            """, ("$message", messageId), ("$room", room)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetInt64(5), reader.GetInt64(6) == 1));
        if (rows.Count != 1) return null;
        var row = rows[0];
        return row with { Eligible = row.Eligible && (await CSource(connection, tx, row.Instance, row.Commit, row.SourceRevision, "", true, ct)).Valid };
    }
    private static Task CInvalidateFeedback(SqliteConnection connection, SqliteTransaction tx, long messageId, CancellationToken ct) =>
        CExecute(connection, tx, """
            INSERT OR IGNORE INTO narrative_invalidations(commit_id,reason,created_at)
              SELECT commit_id,'feedback_withdrawn',$now FROM narrative_dependencies WHERE source_kind='feedback' AND source_id=$source
            """, ct, ("$source", messageId.ToString(CultureInfo.InvariantCulture)), ("$now", DateTimeOffset.UtcNow.ToString("O")));

    // Source deletion removes delivery joins, but must not turn an already acknowledged request into a new effect.
    private async Task<NarrativeMutationResponse?> CFeedbackReplay(string key, string action, object request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = CCommand(connection, null, """
            SELECT result_json FROM narrative_mutations WHERE request_key=$key AND action=$action AND request_hash=$hash LIMIT 2
            """, ("$key", key), ("$action", action), ("$hash", CHash(action, request)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var json = reader.GetString(0);
        if (await reader.ReadAsync(ct)) return null;
        return JsonSerializer.Deserialize<NarrativeMutationResponse>(json);
    }

    private sealed record CStateRow(string Character, string Hash, long Canon, long State);
    private sealed record COverlay(string Id, string Domain, string Text, string Status, long Revision, long Applied,
        string? Commit, long SourceRevision, long Canon, string? Conversation, string? Previous);
    private static COverlay CReadOverlay(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
        reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.GetInt64(7), reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10));
    private static async Task<COverlay?> COverlayById(SqliteConnection connection, SqliteTransaction tx, string instanceId, string id, CancellationToken ct)
    {
        await using var command = CCommand(connection, tx, """
            SELECT id,domain,text,status,revision,applied_state_revision,source_commit_id,source_revision,
              base_canon_revision,conversation_id,previous_id FROM narrative_overlays WHERE instance_id=$i AND id=$id
            """, ("$i", instanceId), ("$id", id));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? CReadOverlay(reader) : null;
    }
    private static async Task<CStateRow?> CState(SqliteConnection connection, SqliteTransaction tx, string instanceId, CancellationToken ct)
    {
        await using var command = CCommand(connection, tx, """
            SELECT ci.character_id,s.canon_hash,s.canon_revision,s.state_revision FROM narrative_continuity_state s
            JOIN character_instance ci ON ci.instance_id=s.instance_id WHERE s.instance_id=$i
            """, ("$i", instanceId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)) : null;
    }
    private static async Task<NarrativeSourceResponse> CSource(SqliteConnection connection, SqliteTransaction tx, string instanceId,
        string? commit, long? expectedRevision, string manualId, bool canonMatches, CancellationToken ct)
    {
        if (commit is null) return new("author_edit", manualId, null, null, expectedRevision ?? 1, canonMatches);
        await using var command = CCommand(connection, tx, """
            SELECT e.conversation_id,e.expected_story_version+1,
              EXISTS(SELECT 1 FROM narrative_commit_state cs JOIN narrative_continuity_state s ON s.instance_id=cs.instance_id
                WHERE cs.commit_id=e.commit_id AND cs.instance_id=$i AND cs.canon_revision=s.canon_revision)
              AND NOT EXISTS(SELECT 1 FROM narrative_invalidations x WHERE x.commit_id=e.commit_id)
              AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=e.commit_id AND o.state<>1)
            FROM narrative_entries e WHERE e.commit_id=$commit AND e.instance_id=$i
            """, ("$i", instanceId), ("$commit", commit));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new("narrative_commit", commit, null, null, expectedRevision ?? 0, false);
        var revision = reader.GetInt64(1);
        return new("narrative_commit", commit, reader.GetString(0), null, revision,
            canonMatches && reader.GetInt64(2) == 1 && (!expectedRevision.HasValue || revision == expectedRevision));
    }
    private static async Task<NarrativeLifePolicyResponse> CPolicy(SqliteConnection connection, SqliteTransaction tx, string instanceId, CancellationToken ct)
    {
        await using var command = CCommand(connection, tx, "SELECT revision,enabled,interval_seconds FROM narrative_life_policy WHERE instance_id=$i", ("$i", instanceId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetInt64(0), reader.GetInt64(1) != 0, reader.GetInt32(2)) : new(0, false, 7200);
    }
    private async Task<NarrativeMutationResponse> CMutate(string instanceId, string? key, string action, object request,
        Func<SqliteConnection, SqliteTransaction, Task<NarrativeMutationResponse>> mutate, CancellationToken ct)
    {
        if (!CKey(key)) return new("invalid", "idempotency_key_required", 0, null);
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var hash = CHash(action, request);
        var replay = await CReplay(connection, tx, instanceId, key!, action, hash, ct);
        if (replay.Found) return replay.Conflict ? new("conflict", "idempotency_key_reused", 0, null)
            : JsonSerializer.Deserialize<NarrativeMutationResponse>(replay.Json!)!;
        var result = await mutate(connection, tx);
        await CRemember(connection, tx, instanceId, key!, action, hash, result, ct);
        await tx.CommitAsync(ct);
        return result;
    }
    private static bool CKey(string? key) => !string.IsNullOrWhiteSpace(key) && key.Length <= 128;
    private static string CHash(string action, object request) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(action + "\n" + JsonSerializer.Serialize(request))));
    private static async Task<(bool Found, bool Conflict, string? Json)> CReplay(SqliteConnection connection, SqliteTransaction tx,
        string instanceId, string key, string action, string hash, CancellationToken ct)
    {
        await using var command = CCommand(connection, tx, "SELECT action,request_hash,result_json FROM narrative_mutations WHERE instance_id=$i AND request_key=$key", ("$i", instanceId), ("$key", key));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (true, reader.GetString(0) != action || reader.GetString(1) != hash, reader.GetString(2)) : (false, false, null);
    }
    private static Task CRemember(SqliteConnection connection, SqliteTransaction tx, string instanceId, string key, string action,
        string hash, object? result, CancellationToken ct) => CExecute(connection, tx, """
            INSERT INTO narrative_mutations(instance_id,request_key,action,request_hash,result_json) VALUES($i,$key,$action,$hash,$result)
            """, ct, ("$i", instanceId), ("$key", key), ("$action", action), ("$hash", hash), ("$result", JsonSerializer.Serialize(result)));
    private static SqliteCommand CCommand(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    private static async Task CExecute(SqliteConnection connection, SqliteTransaction? tx, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    { await using var command = CCommand(connection, tx, sql, parameters); await command.ExecuteNonQueryAsync(ct); }
    private static async Task<object?> CScalar(SqliteConnection connection, SqliteTransaction? tx, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    { await using var command = CCommand(connection, tx, sql, parameters); return await command.ExecuteScalarAsync(ct); }
    private static DateTimeOffset? CTime(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null
        : DateTimeOffset.Parse(reader.GetString(index), CultureInfo.InvariantCulture);
}
