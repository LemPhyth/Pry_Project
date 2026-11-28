using Microsoft.Data.Sqlite;
using Pry.Core.Memory;

namespace Pry.Core.Backup;

internal static class PrivacyRestoreGuard
{
    public static async Task ValidateSourceAsync(string current, CancellationToken token)
    {
        if (!File.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            throw new RestoreTargetRejectedException("需要明确且可读取的原始隐私数据库文件。");
        await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = current, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            await source.OpenAsync(token);
            await using var check = source.CreateCommand(); check.CommandText = "SELECT MAX(version) FROM schema_info";
            if (Convert.ToInt32(await check.ExecuteScalarAsync(token)) > MemoryDatabase.SchemaVersion)
                throw new RestoreTargetRejectedException("较新隐私账属于不支持的数据库版本。");
        }
    }

    public static async Task MergeAsync(string target, string current, CancellationToken token)
    {
        // Recheck after staging too; never infer a path to the user's formal data directory.
        await ValidateSourceAsync(current, token);
        await new MemoryDatabase(target, pooling: false).InitializeAsync(token);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            // Enable SQLite URI parsing on the main connection, otherwise Windows ATTACH treats ?mode=ro as a filename.
            { DataSource = "file:" + target.Replace('\\', '/'), Pooling = false }.ToString());
        await connection.OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; ATTACH DATABASE $source AS privacy";
        cmd.Parameters.AddWithValue("$source", new Uri(current).AbsoluteUri + "?mode=ro");
        await cmd.ExecuteNonQueryAsync(token);
        using var tx = connection.BeginTransaction(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT name FROM privacy.sqlite_master WHERE type='table'";
        var tables = new HashSet<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) tables.Add(reader.GetString(0));
        if (!tables.Contains("memory_tombstones") || !tables.Contains("memory_scopes"))
            throw new RestoreTargetRejectedException("较新隐私账缺少删除与遗忘结构，拒绝不完整合并。");
        if (tables.Contains("character_instance"))
        {
            cmd.CommandText = """
                SELECT COUNT(*) FROM main.character_instance a JOIN privacy.character_instance b
                ON a.local_user_id=b.local_user_id AND a.character_id=b.character_id WHERE a.instance_id<>b.instance_id;
                """;
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) != 0)
                throw new RestoreTargetRejectedException("隐私账来自不同角色实例，不能合并。");
        }
        cmd.CommandText = "PRAGMA privacy.table_info(memory_scopes)";
        var hasPrivacyBoundary = false;
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) hasPrivacyBoundary |= reader.GetString(1) == "privacy_forget_before";
        // A pre-v14 ledger cannot distinguish manual extraction barriers from explicit forgetting.
        // Preserve the older stronger boundary once; never weaken known privacy on upgrade.
        var privacyColumn = hasPrivacyBoundary ? "privacy_forget_before" : "forget_before";
        cmd.CommandText = $$"""
            INSERT OR IGNORE INTO main.memory_tombstones SELECT * FROM privacy.memory_tombstones;
            DELETE FROM main.memories WHERE EXISTS(SELECT 1 FROM main.memory_tombstones t
              WHERE t.memory_id=memories.id OR (t.scope_key=memories.scope_key AND t.fingerprint=memories.fingerprint));
            UPDATE main.memories SET status='superseded' WHERE status='active' AND EXISTS(
              SELECT 1 FROM privacy.memories p WHERE p.id=memories.id AND p.scope_key=memories.scope_key
                AND (p.status<>'active' OR p.state_version>memories.state_version OR p.fingerprint<>memories.fingerprint));
            INSERT OR IGNORE INTO main.memory_scopes(scope_key,character_id,epoch,forget_before,privacy_forget_before)
              SELECT scope_key,character_id,epoch,forget_before,{{privacyColumn}} FROM privacy.memory_scopes;
            -- A surrounding UPSERT DO UPDATE would override nested trigger OR IGNORE with ABORT.
            -- Insert missing scopes, then update normally so recursive invalidations remain idempotent.
            UPDATE main.memory_scopes SET
              epoch=MAX(epoch,(SELECT p.epoch FROM privacy.memory_scopes p WHERE p.scope_key=memory_scopes.scope_key)),
              forget_before=MAX(forget_before,(SELECT p.forget_before FROM privacy.memory_scopes p WHERE p.scope_key=memory_scopes.scope_key)),
              privacy_forget_before=MAX(privacy_forget_before,(SELECT p.{{privacyColumn}} FROM privacy.memory_scopes p WHERE p.scope_key=memory_scopes.scope_key))
              WHERE EXISTS(SELECT 1 FROM privacy.memory_scopes p WHERE p.scope_key=memory_scopes.scope_key);
            INSERT OR IGNORE INTO main.narrative_invalidations
              SELECT d.commit_id,'restore_privacy_boundary',strftime('%Y-%m-%dT%H:%M:%fZ','now')
              FROM main.narrative_dependencies d JOIN main.narrative_entries e ON e.commit_id=d.commit_id
              JOIN main.character_instance i ON i.instance_id=e.instance_id JOIN main.memory_scopes s ON s.scope_key='character:'||i.character_id
              WHERE d.source_kind='message' AND CAST(d.source_id AS INTEGER)<=s.privacy_forget_before;
            UPDATE main.memory_candidates SET state='abandoned',payload='',reason='restored_snapshot' WHERE state IN('pending','claimed');
            UPDATE main.narrative_life_policy SET enabled=0,revision=revision+1;
            UPDATE main.narrative_life_cursor SET next_due_at=NULL,state='disabled',reason='restored_snapshot';
            UPDATE main.narrative_intent_execution SET state='cancelled',last_reason='restored_snapshot'
              WHERE state IN('pending','awaiting_delivery','evaluating','prepared');
            UPDATE main.narrative_intents SET status=2 WHERE intent_id IN
              (SELECT intent_id FROM main.narrative_intent_execution WHERE state='cancelled');
            UPDATE main.narrative_outbox SET state=2,cancel_reason='restored_snapshot' WHERE state=0;
            UPDATE main.api_call_policies SET allow_background=0,revision=revision+1;
            """;
        await cmd.ExecuteNonQueryAsync(token);
        if (tables.Contains("narrative_invalidations"))
        {
            cmd.CommandText = "INSERT OR IGNORE INTO main.narrative_invalidations SELECT * FROM privacy.narrative_invalidations";
            await cmd.ExecuteNonQueryAsync(token);
        }
        if (tables.Contains("narrative_invalid_message_sources"))
        {
            cmd.CommandText = "INSERT OR IGNORE INTO main.narrative_invalid_message_sources SELECT * FROM privacy.narrative_invalid_message_sources";
            await cmd.ExecuteNonQueryAsync(token);
        }
        if (tables.Contains("api_model_calls"))
        {
            cmd.CommandText = """
                INSERT INTO main.api_model_calls SELECT * FROM privacy.api_model_calls WHERE true
                ON CONFLICT(id) DO UPDATE SET
                  completed_at=COALESCE(excluded.completed_at,api_model_calls.completed_at),
                  outcome=CASE WHEN excluded.completed_at IS NOT NULL OR api_model_calls.outcome='started'
                    THEN excluded.outcome ELSE api_model_calls.outcome END,
                  usage_status=CASE WHEN excluded.usage_status='provider' THEN 'provider' ELSE api_model_calls.usage_status END,
                  prompt_tokens=COALESCE(excluded.prompt_tokens,api_model_calls.prompt_tokens),
                  completion_tokens=COALESCE(excluded.completion_tokens,api_model_calls.completion_tokens),
                  total_tokens=COALESCE(excluded.total_tokens,api_model_calls.total_tokens),
                  error_code=CASE WHEN excluded.completed_at IS NOT NULL THEN excluded.error_code ELSE api_model_calls.error_code END,
                  commit_id=COALESCE(excluded.commit_id,api_model_calls.commit_id),
                  delivered_message_id=COALESCE(excluded.delivered_message_id,api_model_calls.delivered_message_id);
                """;
            await cmd.ExecuteNonQueryAsync(token);
        }
        if (tables.Contains("conversation_deletion_fence"))
        {
            cmd.CommandText = """
                INSERT INTO main.conversation_deletion_fence SELECT * FROM privacy.conversation_deletion_fence WHERE true
                ON CONFLICT(conversation_id) DO UPDATE SET deleted_at=MAX(conversation_deletion_fence.deleted_at,excluded.deleted_at);
                INSERT OR IGNORE INTO main.narrative_invalidations
                  SELECT commit_id,'restore_deleted_conversation',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM main.narrative_entries
                    WHERE conversation_id IN(SELECT conversation_id FROM main.conversation_deletion_fence);
                UPDATE main.memories SET status='orphaned',confidence=0.1 WHERE status='active' AND id IN(
                  SELECT memory_id FROM main.memory_evidence WHERE conversation_id IN(SELECT conversation_id FROM main.conversation_deletion_fence));
                DELETE FROM main.reply_plans WHERE conversation_id IN(SELECT conversation_id FROM main.conversation_deletion_fence);
                DELETE FROM main.messages WHERE conversation_id IN(SELECT conversation_id FROM main.conversation_deletion_fence);
                DELETE FROM main.conversations WHERE id IN(SELECT conversation_id FROM main.conversation_deletion_fence);
                """;
            await cmd.ExecuteNonQueryAsync(token);
        }
        if (tables.Contains("sqlite_sequence"))
        {
            // Never reuse identities that newer tombstones already refer to.
            cmd.CommandText = """
                UPDATE main.sqlite_sequence SET seq=MAX(seq,COALESCE((SELECT seq FROM privacy.sqlite_sequence p
                  WHERE p.name=sqlite_sequence.name),seq))
                  WHERE name IN('messages','memories','reply_plans','planned_messages','protocol_events','memory_candidates');
                INSERT INTO main.sqlite_sequence(name,seq)
                  SELECT p.name,p.seq FROM privacy.sqlite_sequence p WHERE p.name IN
                    ('messages','memories','reply_plans','planned_messages','protocol_events','memory_candidates')
                    AND NOT EXISTS(SELECT 1 FROM main.sqlite_sequence m WHERE m.name=p.name);
                """;
            await cmd.ExecuteNonQueryAsync(token);
        }
        cmd.CommandText = "PRAGMA main.integrity_check";
        if (!string.Equals(await cmd.ExecuteScalarAsync(token) as string, "ok", StringComparison.Ordinal))
            throw new BackupIntegrityException("合并隐私账后的数据库完整性检查失败。");
        cmd.CommandText = "PRAGMA main.foreign_key_check";
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            if (await reader.ReadAsync(token)) throw new BackupIntegrityException("合并隐私账后存在失效引用。");
        await tx.CommitAsync(token);
    }
}
