using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Pry.Core.Narrative.Storage;

public sealed partial class NarrativeSqliteStore
{
    /// <summary>Additional v2 state is part of the existing commit transaction, never a second writer.</summary>
    public static async Task<bool> ApplyContinuityAsync(SqliteConnection connection, SqliteTransaction transaction,
        PreparedNarrative prepared, CancellationToken token)
    {
        if (prepared.Commit.Continuity is not { ProposalVersion: 2 } continuity) return prepared.CanonRevision is null;
        var commit = prepared.Commit;
        await using var cmd = connection.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT COUNT(*) FROM narrative_continuity_state s WHERE instance_id=$instance
              AND canon_revision=$canon AND state_revision=$state
              AND NOT EXISTS(SELECT 1 FROM narrative_invalidations WHERE commit_id=$commit)
              AND ($life IS NULL OR EXISTS(SELECT 1 FROM narrative_life_policy p WHERE p.instance_id=s.instance_id
                AND p.enabled=1 AND p.revision=$life));
            """;
        cmd.Parameters.AddWithValue("$instance", commit.InstanceId.Value);
        cmd.Parameters.AddWithValue("$canon", (object?)prepared.CanonRevision ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$state", (object?)prepared.StateRevision ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$life", (object?)prepared.LifeRevision ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$commit", commit.CommitId);
        cmd.Parameters.AddWithValue("$room", commit.ConversationId);
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) != 1) return false;
        foreach (var dependency in prepared.Dependencies.Distinct())
        {
            cmd.CommandText = dependency.Kind switch
            {
                "message" => "SELECT COUNT(*) FROM messages WHERE id=$source AND conversation_id=$room AND NOT EXISTS(SELECT 1 FROM narrative_invalid_message_sources x WHERE x.message_id=messages.id) AND id>COALESCE((SELECT s.privacy_forget_before FROM memory_scopes s JOIN character_instance ci ON s.scope_key='character:'||ci.character_id WHERE ci.instance_id=$instance),0)",
                "memory" => "SELECT COUNT(*) FROM memories WHERE id=$source AND status='active' AND confidence>=0.5 AND state_version=$revision AND character_id=(SELECT character_id FROM character_instance WHERE instance_id=$instance)",
                "commit" => "SELECT COUNT(*) FROM narrative_entries e WHERE commit_id=$source AND instance_id=$instance AND expected_story_version+1=$revision AND NOT EXISTS(SELECT 1 FROM narrative_invalidations x WHERE x.commit_id=e.commit_id)",
                "feedback" => "SELECT COUNT(*) FROM narrative_feedback WHERE message_id=$source AND instance_id=$instance AND revision=$revision AND state='approved'",
                "overlay" => "SELECT COUNT(*) FROM narrative_overlays o JOIN narrative_continuity_state s ON s.instance_id=o.instance_id WHERE o.id=$source AND o.instance_id=$instance AND o.revision=$revision AND o.status='active' AND o.base_canon_revision=s.canon_revision",
                "cognition" => "SELECT COUNT(*) FROM narrative_cognitions WHERE id=$source AND instance_id=$instance AND revision=$revision AND status='active' AND confidence>=0.5",
                _ => "SELECT 0"
            };
            Set("$source", dependency.Id); Set("$revision", dependency.Revision); Set("$room", commit.ConversationId);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) != 1) return false;
            cmd.CommandText = "INSERT INTO narrative_dependencies VALUES($commit,$kind,$source,$revision)";
            Set("$kind", dependency.Kind); await cmd.ExecuteNonQueryAsync(token);
        }
        cmd.CommandText = "INSERT INTO narrative_proposal_payload VALUES($commit,2,$continuity,$knowledge)";
        Set("$continuity", JsonSerializer.Serialize(continuity)); Set("$knowledge", JsonSerializer.Serialize(commit.KnowledgeCandidates));
        await cmd.ExecuteNonQueryAsync(token);
        var nextState = prepared.StateRevision!.Value + (continuity.Changes.Count > 0 ? 1 : 0);
        var pending = prepared.Segments.Count > 0;
        foreach (var change in continuity.Changes)
        {
            if (!NarrativeStateDomains.IsKnown(change.Domain) || change.Text.Length > 320) return false;
            cmd.CommandText = "SELECT id FROM narrative_overlays WHERE instance_id=$instance AND domain=$domain AND status='active' ORDER BY applied_state_revision DESC LIMIT 1";
            Set("$domain", change.Domain); var previous = await cmd.ExecuteScalarAsync(token) as string;
            if (!pending)
            {
                cmd.CommandText = "UPDATE narrative_overlays SET status='superseded' WHERE instance_id=$instance AND domain=$domain AND status='active'";
                await cmd.ExecuteNonQueryAsync(token);
            }
            var overlay = commit.CommitId + ":" + change.Domain;
            cmd.CommandText = """
                INSERT INTO narrative_overlays(id,instance_id,conversation_id,domain,text,source_commit_id,source_revision,
                  base_canon_revision,revision,applied_state_revision,status,previous_id)
                VALUES($overlay,$instance,$room,$domain,$text,$commit,$sourceRevision,$canon,1,$next,$status,$previous);
                INSERT INTO narrative_state_recovery VALUES($overlay,$instance,$next,$sourceRevision,$previous,'available','');
                """;
            Set("$overlay", overlay); Set("$text", change.Text); Set("$sourceRevision", commit.ExpectedStoryVersion + 1);
            Set("$next", nextState); Set("$status", pending ? "pending" : "active"); Set("$previous", (object?)previous ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(token);
        }
        foreach (var cog in commit.KnowledgeCandidates)
        {
            if (cog.InstanceId != commit.InstanceId || cog.Kind is not (CognitionKind.CharacterFiction or CognitionKind.CharacterBelief or CognitionKind.Proposal)
                || cog.Origin != CognitionOrigin.NarrativeProse || !double.IsFinite(cog.Confidence) || cog.Confidence < .5
                || string.IsNullOrWhiteSpace(cog.Claim) || cog.Claim.Length > 320
                || !commit.NarrativeProse.Contains(cog.Claim, StringComparison.Ordinal)
                || cog.EvidenceRefs.Count != 1 || cog.EvidenceRefs[0] != "prose:" + commit.ProposalId) return false;
            // Preserve surrounding qualifiers/negation; an arbitrary quoted substring is not a factual assertion.
            var at = commit.NarrativeProse.IndexOf(cog.Claim, StringComparison.Ordinal);
            var start = at;
            while (start > 0 && !"。！？\n".Contains(commit.NarrativeProse[start - 1])) start--;
            var end = at + cog.Claim.Length;
            while (end < commit.NarrativeProse.Length && !"。！？\n".Contains(commit.NarrativeProse[end])) end++;
            if (end < commit.NarrativeProse.Length) end++;
            cmd.CommandText = """
                INSERT INTO narrative_cognitions(id,instance_id,conversation_id,kind,origin,claim,source_quote,confidence,
                  status,revision,source_commit_id,source_revision)
                VALUES($cog,$instance,$room,$kind,$origin,$claim,$quote,$confidence,$status,1,$commit,$sourceRevision);
                """;
            Set("$cog", cog.CandidateId); Set("$kind", (int)cog.Kind); Set("$origin", (int)cog.Origin);
            Set("$claim", cog.Claim); Set("$quote", commit.NarrativeProse[start..end]); Set("$confidence", cog.Confidence);
            Set("$status", pending ? "pending" : "active"); Set("$sourceRevision", commit.ExpectedStoryVersion + 1);
            await cmd.ExecuteNonQueryAsync(token);
        }
        cmd.CommandText = """
            UPDATE narrative_continuity_state SET state_revision=$next,updated_at=$now WHERE instance_id=$instance;
            INSERT INTO narrative_commit_state VALUES($commit,$instance,$canon,$next,$life,$required);
            """;
        Set("$next", nextState); Set("$now", commit.CommittedAtUtc.ToString("O")); Set("$required", prepared.LifeRevision is null ? 0 : 1);
        await cmd.ExecuteNonQueryAsync(token);
        if (!pending) await ActivateContinuityAsync(connection, transaction, commit.CommitId, token);
        return true;

        void Set(string name, object value)
        { if (cmd.Parameters.Contains(name)) cmd.Parameters[name].Value = value; else cmd.Parameters.AddWithValue(name, value); }
    }

    public static async Task<bool> ContinuityCanDeliverAsync(SqliteConnection connection, SqliteTransaction transaction,
        string commitId, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT NOT EXISTS(SELECT 1 FROM narrative_invalidations WHERE commit_id=$commit)
              AND NOT EXISTS(SELECT 1 FROM narrative_commit_state c JOIN narrative_continuity_state s ON s.instance_id=c.instance_id
                WHERE c.commit_id=$commit AND (c.canon_revision<>s.canon_revision OR c.state_revision<>s.state_revision
                  OR (c.life_required=1 AND NOT EXISTS(SELECT 1 FROM narrative_life_policy p
                    WHERE p.instance_id=c.instance_id AND p.enabled=1 AND p.revision=c.life_revision))));
            """;
        cmd.Parameters.AddWithValue("$commit", commitId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) == 1;
    }

    public static async Task ActivateContinuityAsync(SqliteConnection connection, SqliteTransaction transaction,
        string commitId, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE narrative_overlays SET status='superseded' WHERE status='active' AND EXISTS(
              SELECT 1 FROM narrative_overlays n WHERE n.source_commit_id=$commit AND n.instance_id=narrative_overlays.instance_id
                AND n.domain=narrative_overlays.domain AND n.id<>narrative_overlays.id);
            UPDATE narrative_overlays SET status='active' WHERE source_commit_id=$commit AND status='pending';
            UPDATE narrative_cognitions SET status='active' WHERE source_commit_id=$commit AND status='pending';
            INSERT INTO narrative_life_cursor(instance_id,conversation_id,source_commit_id,next_due_at,last_advanced_at,state,reason)
            SELECT c.instance_id,e.conversation_id,$commit,
              CASE WHEN p.enabled=1 AND EXISTS(SELECT 1 FROM narrative_overlays o WHERE o.instance_id=c.instance_id
                AND o.domain='motive' AND o.status='active' AND o.text<>'')
              THEN strftime('%Y-%m-%dT%H:%M:%fZ',e.committed_at_utc,'+'||p.interval_seconds||' seconds') ELSE NULL END,
              e.committed_at_utc,'idle','awaiting_due'
              FROM narrative_commit_state c JOIN narrative_entries e ON e.commit_id=c.commit_id
              JOIN narrative_life_policy p ON p.instance_id=c.instance_id WHERE c.commit_id=$commit
            ON CONFLICT(instance_id) DO UPDATE SET conversation_id=excluded.conversation_id,source_commit_id=excluded.source_commit_id,
              next_due_at=excluded.next_due_at,last_advanced_at=excluded.last_advanced_at,state='idle',reason='awaiting_due';
            """;
        cmd.Parameters.AddWithValue("$commit", commitId); await cmd.ExecuteNonQueryAsync(token);
    }
}
