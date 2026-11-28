using Microsoft.Data.Sqlite;
using Pry.Core.Narrative.Storage;

namespace Pry.Core.Memory;

public sealed partial class MemoryDatabase
{
    internal const string ContinuityDdl = """
        CREATE TABLE IF NOT EXISTS narrative_continuity_state(
          instance_id TEXT PRIMARY KEY REFERENCES character_instance(instance_id),
          canon_hash TEXT NOT NULL,canon_revision INTEGER NOT NULL DEFAULT 1,
          state_revision INTEGER NOT NULL DEFAULT 0,updated_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS narrative_proposal_payload(
          commit_id TEXT PRIMARY KEY REFERENCES narrative_entries(commit_id) ON DELETE CASCADE,
          proposal_version INTEGER NOT NULL,continuity_json TEXT NOT NULL,knowledge_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS narrative_commit_state(
          commit_id TEXT PRIMARY KEY REFERENCES narrative_entries(commit_id) ON DELETE CASCADE,
          instance_id TEXT NOT NULL REFERENCES character_instance(instance_id),
          canon_revision INTEGER NOT NULL,state_revision INTEGER NOT NULL,
          life_revision INTEGER NULL,life_required INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS narrative_dependencies(
          commit_id TEXT NOT NULL REFERENCES narrative_entries(commit_id) ON DELETE CASCADE,
          source_kind TEXT NOT NULL,source_id TEXT NOT NULL,source_revision INTEGER NOT NULL,
          PRIMARY KEY(commit_id,source_kind,source_id));
        CREATE INDEX IF NOT EXISTS ix_narrative_dependency_source ON narrative_dependencies(source_kind,source_id);
        -- Text-free tombstones survive source deletion and are merged when restoring a snapshot.
        CREATE TABLE IF NOT EXISTS narrative_invalidations(
          commit_id TEXT PRIMARY KEY,reason TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS narrative_invalid_message_sources(
          message_id INTEGER PRIMARY KEY,commit_id TEXT NOT NULL,reason TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS narrative_overlays(
          id TEXT PRIMARY KEY,instance_id TEXT NOT NULL REFERENCES character_instance(instance_id),
          conversation_id TEXT NULL,domain TEXT NOT NULL,text TEXT NOT NULL,
          source_commit_id TEXT NULL REFERENCES narrative_entries(commit_id) ON DELETE CASCADE,
          source_revision INTEGER NOT NULL,base_canon_revision INTEGER NOT NULL,
          revision INTEGER NOT NULL DEFAULT 1,applied_state_revision INTEGER NOT NULL,
          status TEXT NOT NULL,previous_id TEXT NULL);
        CREATE INDEX IF NOT EXISTS ix_narrative_overlay_scope ON narrative_overlays(instance_id,domain,status,applied_state_revision DESC);
        CREATE TABLE IF NOT EXISTS narrative_state_recovery(
          overlay_id TEXT PRIMARY KEY,instance_id TEXT NOT NULL,
          expected_state_revision INTEGER NOT NULL,expected_source_revision INTEGER NOT NULL,
          before_overlay_id TEXT NULL,outcome TEXT NOT NULL DEFAULT 'available',reason TEXT NOT NULL DEFAULT '');
        CREATE TABLE IF NOT EXISTS narrative_cognitions(
          id TEXT PRIMARY KEY,instance_id TEXT NOT NULL REFERENCES character_instance(instance_id),
          conversation_id TEXT NOT NULL,kind INTEGER NOT NULL,origin INTEGER NOT NULL,
          claim TEXT NOT NULL,source_quote TEXT NOT NULL,confidence REAL NOT NULL,
          status TEXT NOT NULL,revision INTEGER NOT NULL DEFAULT 1,
          source_commit_id TEXT NOT NULL REFERENCES narrative_entries(commit_id) ON DELETE CASCADE,
          source_revision INTEGER NOT NULL,confirmation_id TEXT NULL);
        CREATE INDEX IF NOT EXISTS ix_narrative_cognition_scope ON narrative_cognitions(instance_id,status,id);
        CREATE TABLE IF NOT EXISTS narrative_feedback(
          message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
          instance_id TEXT NOT NULL REFERENCES character_instance(instance_id),
          source_commit_id TEXT NOT NULL REFERENCES narrative_entries(commit_id) ON DELETE CASCADE,
          state TEXT NOT NULL,revision INTEGER NOT NULL,idempotency_key TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS narrative_experience(
          message_id INTEGER PRIMARY KEY REFERENCES narrative_feedback(message_id) ON DELETE CASCADE,
          instance_id TEXT NOT NULL,source_commit_id TEXT NOT NULL,
          body TEXT NOT NULL,status TEXT NOT NULL,revision INTEGER NOT NULL,feedback_revision INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_narrative_experience_scope ON narrative_experience(instance_id,status,message_id DESC);
        CREATE TABLE IF NOT EXISTS narrative_mutations(
          instance_id TEXT NOT NULL,request_key TEXT NOT NULL,action TEXT NOT NULL,
          request_hash TEXT NOT NULL,result_json TEXT NOT NULL,PRIMARY KEY(instance_id,request_key));
        CREATE TABLE IF NOT EXISTS narrative_life_policy(
          instance_id TEXT PRIMARY KEY REFERENCES character_instance(instance_id),
          revision INTEGER NOT NULL DEFAULT 0,enabled INTEGER NOT NULL DEFAULT 0,interval_seconds INTEGER NOT NULL DEFAULT 7200);
        CREATE TABLE IF NOT EXISTS narrative_life_cursor(
          instance_id TEXT PRIMARY KEY REFERENCES character_instance(instance_id),conversation_id TEXT NOT NULL,
          source_commit_id TEXT NULL,next_due_at TEXT NULL,last_advanced_at TEXT NULL,last_intent_id TEXT NULL,
          state TEXT NOT NULL DEFAULT 'idle',reason TEXT NOT NULL DEFAULT 'no_motive');
        CREATE TABLE IF NOT EXISTS narrative_inheritance(
          instance_id TEXT NOT NULL,item TEXT NOT NULL,outcome TEXT NOT NULL,
          reason TEXT NOT NULL,source_revision INTEGER NULL,PRIMARY KEY(instance_id,item));

        CREATE TRIGGER IF NOT EXISTS narrative_invalidation_apply AFTER INSERT ON narrative_invalidations BEGIN
          INSERT OR IGNORE INTO narrative_invalidations(commit_id,reason,created_at)
          SELECT id,NEW.reason,NEW.created_at FROM (
            WITH RECURSIVE affected(id) AS (
              SELECT NEW.commit_id UNION SELECT d.commit_id FROM narrative_dependencies d JOIN affected a ON d.source_id=a.id
              WHERE d.source_kind='commit') SELECT id FROM affected) WHERE id<>NEW.commit_id;
          INSERT OR IGNORE INTO narrative_invalid_message_sources
            SELECT CAST(o.delivered_message_id AS INTEGER),o.commit_id,x.reason FROM narrative_outbox o
            JOIN narrative_invalidations x ON x.commit_id=o.commit_id
            JOIN narrative_proposal_payload p ON p.commit_id=o.commit_id AND p.proposal_version=2
            WHERE o.delivered_message_id IS NOT NULL;
          UPDATE planned_messages SET content='[失效来源已清除]',sticker_id=NULL WHERE reply_plan_id IN
            (SELECT id FROM reply_plans WHERE commit_token IN(SELECT commit_id FROM narrative_invalidations));
          DELETE FROM protocol_events WHERE subject_message_id IN(SELECT message_id FROM narrative_invalid_message_sources);
          UPDATE narrative_continuity_state SET state_revision=state_revision+1
            WHERE instance_id IN(SELECT e.instance_id FROM narrative_entries e WHERE e.commit_id IN(
              WITH RECURSIVE affected(id) AS (
                SELECT NEW.commit_id UNION SELECT d.commit_id FROM narrative_dependencies d JOIN affected a ON d.source_id=a.id
                WHERE d.source_kind='commit') SELECT id FROM affected));
          UPDATE narrative_entries SET narrative_prose='[来源已失效]',actions_json='[]'
            WHERE commit_id IN(SELECT commit_id FROM narrative_invalidations);
          UPDATE narrative_proposal_payload SET continuity_json='{}',knowledge_json='[]'
            WHERE commit_id IN(SELECT commit_id FROM narrative_invalidations);
          UPDATE narrative_outbox SET text='[来源已失效]',state=CASE WHEN state=1 THEN state ELSE 2 END,
            cancel_reason=CASE WHEN state=1 THEN cancel_reason ELSE 'source_invalidated' END
            WHERE commit_id IN(SELECT commit_id FROM narrative_invalidations);
          UPDATE narrative_intent_execution SET state='cancelled',last_reason='source_invalidated'
            WHERE state IN('pending','awaiting_delivery','evaluating','prepared') AND intent_id IN
              (SELECT intent_id FROM narrative_intents WHERE source_commit_id IN(SELECT commit_id FROM narrative_invalidations));
          UPDATE narrative_intents SET status=2,topic='' WHERE source_commit_id IN(SELECT commit_id FROM narrative_invalidations);
          DELETE FROM narrative_cognitions WHERE source_commit_id IN(SELECT commit_id FROM narrative_invalidations);
          DELETE FROM narrative_overlays WHERE source_commit_id IN(SELECT commit_id FROM narrative_invalidations);
          UPDATE narrative_feedback SET state='revoked',revision=revision+1 WHERE state<>'revoked'
            AND source_commit_id IN(SELECT commit_id FROM narrative_invalidations);
          UPDATE narrative_experience SET body='',status='source_invalidated',revision=revision+1 WHERE status<>'source_invalidated'
            AND source_commit_id IN(SELECT commit_id FROM narrative_invalidations);
          UPDATE narrative_life_cursor SET next_due_at=NULL,state='source_invalidated',reason='source_invalidated'
            WHERE source_commit_id IN(SELECT commit_id FROM narrative_invalidations);
          UPDATE api_model_calls SET outcome='cancelled',error_code='source_invalidated'
            WHERE outcome='accepted' AND delivered_message_id IS NULL AND commit_id IN(SELECT commit_id FROM narrative_invalidations);
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_source_commit_deleted BEFORE DELETE ON narrative_entries BEGIN
          INSERT OR IGNORE INTO narrative_invalidations VALUES(OLD.commit_id,'source_deleted',strftime('%Y-%m-%dT%H:%M:%fZ','now'));
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_source_message_deleted BEFORE DELETE ON messages BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'source_message_deleted',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE source_kind='message' AND source_id=CAST(OLD.id AS TEXT);
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_feedback_deleted BEFORE DELETE ON narrative_feedback BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'feedback_removed',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE source_kind='feedback' AND source_id=CAST(OLD.message_id AS TEXT);
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_overlay_deleted BEFORE DELETE ON narrative_overlays BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'state_source_removed',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE source_kind='overlay' AND source_id=OLD.id;
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_cognition_changed AFTER UPDATE OF revision,claim,kind,origin,status ON narrative_cognitions
        WHEN OLD.revision<>NEW.revision OR OLD.claim<>NEW.claim OR OLD.kind<>NEW.kind OR OLD.origin<>NEW.origin OR OLD.status<>NEW.status BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'cognition_changed',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE source_kind='cognition' AND source_id=OLD.id;
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_cognition_deleted BEFORE DELETE ON narrative_cognitions BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'cognition_removed',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE source_kind='cognition' AND source_id=OLD.id;
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_overlay_reverted AFTER UPDATE OF status ON narrative_overlays
        WHEN NEW.status='reverted' AND OLD.status<>'reverted' BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'state_reverted',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE source_kind='overlay' AND source_id=OLD.id;
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_feedback_changed AFTER UPDATE OF state,revision ON narrative_feedback
        WHEN OLD.revision<>NEW.revision OR OLD.state<>NEW.state BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'feedback_changed',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE source_kind='feedback' AND source_id=CAST(OLD.message_id AS TEXT) AND source_revision<>NEW.revision;
        END;
        DROP TRIGGER IF EXISTS narrative_memory_deleted;
        CREATE TRIGGER narrative_memory_deleted BEFORE DELETE ON memories BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'memory_forgotten',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE (source_kind='memory' AND source_id=CAST(OLD.id AS TEXT))
              OR (source_kind='message' AND (source_id IN(SELECT CAST(message_id AS TEXT) FROM memory_evidence WHERE memory_id=OLD.id)
                OR (OLD.source_message_id IS NOT NULL AND source_id=CAST(OLD.source_message_id AS TEXT))));
          INSERT OR IGNORE INTO narrative_invalid_message_sources(message_id,commit_id,reason)
            SELECT message_id,'memory:'||CAST(OLD.id AS TEXT),'memory_forgotten' FROM memory_evidence WHERE memory_id=OLD.id;
          INSERT OR IGNORE INTO narrative_invalid_message_sources(message_id,commit_id,reason)
            SELECT OLD.source_message_id,'memory:'||CAST(OLD.id AS TEXT),'memory_forgotten' WHERE OLD.source_message_id IS NOT NULL;
        END;
        DROP TRIGGER IF EXISTS narrative_forget_boundary;
        CREATE TRIGGER narrative_forget_boundary AFTER UPDATE OF privacy_forget_before ON memory_scopes
        WHEN NEW.privacy_forget_before>OLD.privacy_forget_before BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT DISTINCT d.commit_id,'explicit_forget_boundary',strftime('%Y-%m-%dT%H:%M:%fZ','now')
            FROM narrative_dependencies d JOIN narrative_entries e ON e.commit_id=d.commit_id
            JOIN character_instance ci ON ci.instance_id=e.instance_id
            WHERE ci.character_id=NEW.character_id AND NEW.scope_key='character:'||ci.character_id
              AND d.source_kind='message'
              AND CAST(d.source_id AS INTEGER) BETWEEN 1 AND NEW.privacy_forget_before;
        END;
        CREATE TRIGGER IF NOT EXISTS narrative_memory_changed AFTER UPDATE OF summary,status,confidence,kind ON memories
        WHEN OLD.summary<>NEW.summary OR (OLD.status='active' AND NEW.status<>'active')
          OR (OLD.confidence>=0.5 AND NEW.confidence<0.5) OR OLD.kind<>NEW.kind BEGIN
          INSERT OR IGNORE INTO narrative_invalidations
          SELECT commit_id,'memory_corrected',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_dependencies
            WHERE (source_kind='memory' AND source_id=CAST(OLD.id AS TEXT)) OR (source_kind='message'
              AND source_id IN(SELECT CAST(message_id AS TEXT) FROM memory_evidence WHERE memory_id=OLD.id));
        END;
        """;

    private static async Task InitializeContinuityAsync(SqliteConnection connection, CancellationToken token,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = NarrativeStorageSchema.BaselineDdl;
        await command.ExecuteNonQueryAsync(token);
        var columns = new HashSet<string>(); var oldMessageNotNull = false;
        command.CommandText = "PRAGMA table_info(narrative_intent_execution)";
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                columns.Add(reader.GetString(1));
                if (reader.GetString(1) == "source_message_id") oldMessageNotNull = reader.GetInt32(3) != 0;
            }
        if (oldMessageNotNull)
        {
            command.CommandText = """
                ALTER TABLE narrative_intent_execution RENAME TO narrative_intent_execution_pre14;
                CREATE TABLE narrative_intent_execution(
                  intent_id TEXT PRIMARY KEY REFERENCES narrative_intents(intent_id) ON DELETE CASCADE,
                  conversation_id TEXT NOT NULL,source_message_id INTEGER NULL,request_key TEXT NOT NULL,
                  state TEXT NOT NULL DEFAULT 'pending',next_check_at TEXT NOT NULL,started_at TEXT NULL,
                  result_commit_id TEXT NULL,last_reason TEXT NOT NULL DEFAULT '',delivered_message_id INTEGER NULL,
                  source_kind TEXT NOT NULL DEFAULT 'user_message',claim_token TEXT NULL,UNIQUE(conversation_id,request_key));
                INSERT INTO narrative_intent_execution(intent_id,conversation_id,source_message_id,request_key,state,
                  next_check_at,started_at,result_commit_id,last_reason,delivered_message_id)
                SELECT intent_id,conversation_id,source_message_id,request_key,state,next_check_at,started_at,
                  result_commit_id,last_reason,delivered_message_id FROM narrative_intent_execution_pre14;
                DROP TABLE narrative_intent_execution_pre14;
                CREATE INDEX ix_narrative_intent_due ON narrative_intent_execution(state,next_check_at);
                """;
            await command.ExecuteNonQueryAsync(token);
        }
        else
        {
            if (!columns.Contains("source_kind"))
            { command.CommandText = "ALTER TABLE narrative_intent_execution ADD COLUMN source_kind TEXT NOT NULL DEFAULT 'user_message'"; await command.ExecuteNonQueryAsync(token); }
            if (!columns.Contains("claim_token"))
            { command.CommandText = "ALTER TABLE narrative_intent_execution ADD COLUMN claim_token TEXT NULL"; await command.ExecuteNonQueryAsync(token); }
        }
        command.CommandText = ContinuityDdl;
        await command.ExecuteNonQueryAsync(token);
    }
}
