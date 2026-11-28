using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Pry.Core.Narrative.Storage;

public sealed partial class NarrativeSqliteStore
{
    // The same persisted queue hosts manual follow-ups, native model proposals and scene events.
    // A proposal cannot be evaluated until its source was committed and any outbound part actually delivered.
    public async Task SynchronizeLifeQueueAsync(DateTimeOffset now, CancellationToken token)
    {
        await using var tx = await BeginAsync(token);
        // Visibility is independent of permission to evaluate. Keep pause reasons current even
        // for future items that do not reach the due-time eligibility check on this wake.
        await using (var reasons = Command("""
            UPDATE narrative_intent_execution AS x SET last_reason=CASE WHEN EXISTS(
              SELECT 1 FROM narrative_intents i JOIN narrative_life_policy p ON p.instance_id=i.instance_id
              WHERE i.intent_id=x.intent_id AND p.enabled=0) THEN 'life_disabled' ELSE 'awaiting_due' END
            WHERE x.state='pending' AND x.source_kind IN('narrative_commit','scene') AND (
              EXISTS(SELECT 1 FROM narrative_intents i JOIN narrative_life_policy p ON p.instance_id=i.instance_id
                WHERE i.intent_id=x.intent_id AND p.enabled=0) OR x.last_reason='life_disabled');
            """, tx))
            await reasons.ExecuteNonQueryAsync(token);
        await using var query = Command("""
            SELECT i.intent_id,e.conversation_id FROM narrative_intents i
            JOIN narrative_entries e ON e.commit_id=i.source_commit_id AND e.instance_id=i.instance_id
            JOIN narrative_commit_state cs ON cs.commit_id=e.commit_id AND cs.instance_id=e.instance_id
            JOIN narrative_continuity_state current ON current.instance_id=cs.instance_id AND current.canon_revision=cs.canon_revision
            JOIN narrative_life_policy p ON p.instance_id=i.instance_id
            WHERE i.status=0 AND i.earliest_due_at_utc IS NOT NULL AND i.latest_due_at_utc IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM narrative_intent_execution x WHERE x.intent_id=i.intent_id)
              AND NOT EXISTS(SELECT 1 FROM narrative_invalidations v WHERE v.commit_id=e.commit_id)
              AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=e.commit_id AND o.state<>1)
              AND NOT EXISTS(SELECT 1 FROM conversation_deletion_fence d WHERE d.conversation_id=e.conversation_id)
            ORDER BY i.earliest_due_at_utc,i.intent_id LIMIT 64;
            """, tx);
        var native = new List<(string Id, string Room)>();
        await using (var reader = await query.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) native.Add((reader.GetString(0), reader.GetString(1)));
        var available = 64 - await PendingCountAsync(tx, token);
        foreach (var intent in native.Take(Math.Max(0, available)))
        {
            await using var insert = Command("""
                INSERT OR IGNORE INTO narrative_intent_execution(intent_id,conversation_id,source_message_id,request_key,
                  state,next_check_at,source_kind,last_reason)
                SELECT intent_id,$room,NULL,'native:'||intent_id,'pending',earliest_due_at_utc,'narrative_commit',
                  CASE WHEN (SELECT enabled FROM narrative_life_policy p WHERE p.instance_id=narrative_intents.instance_id)=1
                    THEN 'awaiting_due' ELSE 'life_disabled' END
                FROM narrative_intents WHERE intent_id=$id;
                """, tx);
            insert.Parameters.AddWithValue("$id", intent.Id); insert.Parameters.AddWithValue("$room", intent.Room);
            await insert.ExecuteNonQueryAsync(token);
        }
        available = 64 - await PendingCountAsync(tx, token);
        if (available > 0)
        {
            await using var scenes = Command("""
                SELECT c.instance_id,c.conversation_id,c.source_commit_id,c.next_due_at,
                  (SELECT o.text FROM narrative_overlays o WHERE o.instance_id=c.instance_id AND o.domain='motive'
                    AND o.status='active' AND o.text<>'' ORDER BY o.applied_state_revision DESC,o.id DESC LIMIT 1)
                FROM narrative_life_cursor c JOIN narrative_life_policy p ON p.instance_id=c.instance_id AND p.enabled=1
                JOIN narrative_entries e ON e.commit_id=c.source_commit_id AND e.instance_id=c.instance_id
                  AND e.conversation_id=c.conversation_id
                JOIN narrative_commit_state cs ON cs.commit_id=e.commit_id AND cs.instance_id=e.instance_id
                JOIN narrative_continuity_state current ON current.instance_id=cs.instance_id AND current.canon_revision=cs.canon_revision
                WHERE c.next_due_at IS NOT NULL AND julianday(c.next_due_at)<=julianday($now)
                  AND c.state<>'queued'
                  AND NOT EXISTS(SELECT 1 FROM narrative_invalidations v WHERE v.commit_id=e.commit_id)
                  AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=e.commit_id AND o.state<>1)
                  AND NOT EXISTS(SELECT 1 FROM conversation_deletion_fence d WHERE d.conversation_id=e.conversation_id)
                  AND EXISTS(SELECT 1 FROM narrative_overlays o WHERE o.instance_id=c.instance_id AND o.domain='motive'
                    AND o.status='active' AND o.text<>'')
                ORDER BY c.next_due_at,c.instance_id LIMIT $limit;
                """, tx);
            scenes.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O")); scenes.Parameters.AddWithValue("$limit", available);
            var candidates = new List<(string Instance, string Room, string Commit, string Due, string Motive)>();
            await using (var reader = await scenes.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) candidates.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
            foreach (var scene in candidates)
            {
                var id = "scene-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scene.Instance + "|" + scene.Commit + "|" + scene.Due)));
                // Long offline periods produce one current evaluation window, not one event per missed interval.
                await using var insert = Command("""
                    INSERT OR IGNORE INTO narrative_intents(intent_id,instance_id,topic,status,source_commit_id,
                      earliest_due_at_utc,latest_due_at_utc,proactive_send_permitted)
                    VALUES($id,$instance,$topic,0,$commit,$now,$expires,0);
                    INSERT OR IGNORE INTO narrative_intent_execution(intent_id,conversation_id,source_message_id,request_key,
                      state,next_check_at,source_kind)
                    VALUES($id,$room,NULL,$id,'pending',$now,'scene');
                    UPDATE narrative_life_cursor SET state='queued',reason='scene_due',last_intent_id=$id
                      WHERE instance_id=$instance AND source_commit_id=$commit AND next_due_at=$due;
                    """, tx);
                foreach (var (name, value) in new (string, object)[] { ("$id", id), ("$instance", scene.Instance), ("$topic", scene.Motive),
                    ("$commit", scene.Commit), ("$room", scene.Room), ("$due", scene.Due), ("$now", now.ToUniversalTime().ToString("O")),
                    ("$expires", now.AddDays(1).ToUniversalTime().ToString("O")) }) insert.Parameters.AddWithValue(name, value);
                await insert.ExecuteNonQueryAsync(token);
            }
        }
        await tx.CommitAsync(token);
    }

    private async Task<int> PendingCountAsync(SqliteTransaction transaction, CancellationToken token)
    {
        await using var count = Command("SELECT COUNT(*) FROM narrative_intent_execution WHERE state IN ('pending','evaluating','prepared','awaiting_delivery')", transaction);
        return Convert.ToInt32(await count.ExecuteScalarAsync(token));
    }

    public async Task<(bool Enabled, long Revision)> LifePolicyForScheduledAsync(string id, CancellationToken token)
    {
        await using var command = Command("""
            SELECT p.enabled,p.revision FROM narrative_life_policy p JOIN narrative_intents i ON i.instance_id=p.instance_id
            WHERE i.intent_id=$id
            """, null);
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? (reader.GetBoolean(0), reader.GetInt64(1)) : (false, 0);
    }
}
