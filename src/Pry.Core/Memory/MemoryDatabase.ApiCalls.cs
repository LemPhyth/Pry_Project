using Microsoft.Data.Sqlite;
using Pry.Core.Models;
using System.Globalization;
using Pry.Contracts;

namespace Pry.Core.Memory;

public sealed partial class MemoryDatabase
{
    private static async Task InitializeApiCallsAsync(SqliteConnection connection, CancellationToken token,
        SqliteTransaction? transaction = null)
    {
        await using var cmd = connection.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS api_call_policies(
              model_id TEXT PRIMARY KEY, revision INTEGER NOT NULL,
              allow_background INTEGER NOT NULL DEFAULT 0, daily_background_limit INTEGER NOT NULL DEFAULT 3);
            CREATE TABLE IF NOT EXISTS api_model_calls(
              id TEXT PRIMARY KEY, model_id TEXT NOT NULL, model_name TEXT NOT NULL,
              character_id TEXT NOT NULL, conversation_id TEXT NOT NULL, purpose TEXT NOT NULL,
              turn_id INTEGER NOT NULL, generation_id INTEGER NOT NULL, policy_revision INTEGER NOT NULL,
              started_at TEXT NOT NULL, completed_at TEXT NULL, outcome TEXT NOT NULL DEFAULT 'started',
              usage_status TEXT NOT NULL DEFAULT 'unknown', prompt_tokens INTEGER NULL,
              completion_tokens INTEGER NULL, total_tokens INTEGER NULL, error_code TEXT NULL,
              commit_id TEXT NULL, delivered_message_id INTEGER NULL);
            CREATE INDEX IF NOT EXISTS ix_api_calls_model_time ON api_model_calls(model_id,started_at);
            CREATE INDEX IF NOT EXISTS ix_api_calls_commit ON api_model_calls(commit_id);
            """;
        await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task<ApiCallPolicy> GetApiCallPolicyAsync(string modelId, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT revision,allow_background,daily_background_limit FROM api_call_policies WHERE model_id=$model";
        cmd.Parameters.AddWithValue("$model", modelId);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(modelId, reader.GetInt64(0), reader.GetInt64(1) != 0, reader.GetInt32(2)) : new(modelId);
    }

    public async Task<ApiCallPolicy?> SaveApiCallPolicyAsync(string modelId, long expectedRevision,
        bool allowBackground, int dailyLimit, CancellationToken token = default)
    {
        if (expectedRevision < 0 || dailyLimit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(dailyLimit));
        await using var connection = await OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO api_call_policies(model_id,revision,allow_background,daily_background_limit)
            SELECT $model,1,$allow,$limit WHERE $expected=0 OR EXISTS(
              SELECT 1 FROM api_call_policies WHERE model_id=$model)
            ON CONFLICT(model_id) DO UPDATE SET revision=revision+1,
              allow_background=excluded.allow_background,daily_background_limit=excluded.daily_background_limit
              WHERE revision=$expected
            RETURNING revision;
            """;
        cmd.Parameters.AddWithValue("$model", modelId); cmd.Parameters.AddWithValue("$expected", expectedRevision);
        cmd.Parameters.AddWithValue("$allow", allowBackground ? 1 : 0); cmd.Parameters.AddWithValue("$limit", dailyLimit);
        var revision = await cmd.ExecuteScalarAsync(token);
        return revision is null ? null : new(modelId, Convert.ToInt64(revision), allowBackground, dailyLimit);
    }

    // The conditional insert is the outgoing-attempt reservation. No FK to deletable chat content.
    public async Task<long?> TryBeginApiCallAsync(string id, string modelId, string modelName,
        ApiCallIdentity identity, DateTimeOffset now, int overallLimit = 0, CancellationToken token = default)
    {
        if (!ApiCallPurposes.IsKnown(identity.Purpose))
            throw new ArgumentException("Unknown API call purpose.", nameof(identity));
        var start = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        await using var connection = await OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO api_model_calls(id,model_id,model_name,character_id,conversation_id,purpose,
              turn_id,generation_id,policy_revision,started_at)
            SELECT $id,$model,$name,$character,$room,$purpose,$turn,$generation,
              COALESCE((SELECT revision FROM api_call_policies WHERE model_id=$model),0),$now
            WHERE ($overall=0 OR (SELECT COUNT(*) FROM api_model_calls) < $overall)
              AND ($purpose NOT IN ('background_followup','background_embedding','background_intent','background_scene') OR EXISTS(
                SELECT 1 FROM api_call_policies p WHERE p.model_id=$model AND p.allow_background=1
                AND (SELECT COUNT(*) FROM api_model_calls c WHERE c.model_id=$model
                  AND c.purpose IN ('background_followup','background_embedding','background_intent','background_scene') AND c.started_at >= $start AND c.started_at < $end)
                    < p.daily_background_limit))
            RETURNING policy_revision;
            """;
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$model", modelId);
        cmd.Parameters.AddWithValue("$name", modelName); cmd.Parameters.AddWithValue("$character", identity.CharacterId);
        cmd.Parameters.AddWithValue("$room", identity.ConversationId); cmd.Parameters.AddWithValue("$purpose", identity.Purpose);
        cmd.Parameters.AddWithValue("$turn", identity.TurnId); cmd.Parameters.AddWithValue("$generation", identity.GenerationId);
        cmd.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$start", start.ToString("O")); cmd.Parameters.AddWithValue("$end", start.AddDays(1).ToString("O"));
        cmd.Parameters.AddWithValue("$overall", overallLimit);
        var revision = await cmd.ExecuteScalarAsync(token);
        return revision is null ? null : Convert.ToInt64(revision);
    }

    public async Task FinishApiCallAsync(string id, string outcome, string? errorCode, ChatUsageReport? usage,
        DateTimeOffset now, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token); await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE api_model_calls SET completed_at=$now,outcome=$outcome,error_code=$error,
              usage_status=$status,prompt_tokens=$prompt,completion_tokens=$completion,total_tokens=$total
            WHERE id=$id AND outcome='started';
            """;
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$outcome", outcome); cmd.Parameters.AddWithValue("$error", (object?)errorCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", usage is null ? "unknown" : "provider");
        cmd.Parameters.AddWithValue("$prompt", (object?)usage?.PromptTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$completion", (object?)usage?.CompletionTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$total", (object?)usage?.TotalTokens ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task<bool> HasReachedApiAcceptanceLimitAsync(int limit, CancellationToken token = default)
    {
        if (limit <= 0) return false;
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) >= $limit FROM api_model_calls";
        command.Parameters.AddWithValue("$limit", limit);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token)) != 0;
    }

    public async Task SetApiCallValidationAsync(string id, string outcome, string? errorCode, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token); await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE api_model_calls SET outcome=$outcome,error_code=$error WHERE id=$id AND outcome='response_completed'";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$outcome", outcome);
        cmd.Parameters.AddWithValue("$error", (object?)errorCode ?? DBNull.Value); await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task RecoverApiCallsAsync(DateTimeOffset now, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token); await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE api_model_calls SET outcome='interrupted',error_code='host_restarted',
              completed_at=COALESCE(completed_at,$now)
            WHERE outcome IN ('started','response_completed','accepted') AND delivered_message_id IS NULL;
            """;
        cmd.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O")); await cmd.ExecuteNonQueryAsync(token);
    }

    public static async Task<bool> ApiCallCanCommitAsync(SqliteConnection connection, SqliteTransaction transaction,
        string callId, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT COUNT(*) FROM api_model_calls c WHERE c.id=$id AND
              c.purpose IN ('foreground_chat','foreground_other','background_followup','background_embedding','background_intent','background_scene') AND
              (c.purpose NOT IN ('background_followup','background_embedding','background_intent','background_scene') OR EXISTS(
                SELECT 1 FROM api_call_policies p WHERE p.model_id=c.model_id
                  AND p.allow_background=1 AND p.revision=c.policy_revision));
            """;
        cmd.Parameters.AddWithValue("$id", callId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) == 1;
    }

    public async Task<ApiUsageSnapshot> GetApiUsageAsync(string modelId, DateTimeOffset start, DateTimeOffset end,
        CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var summary = connection.CreateCommand();
        summary.CommandText = """
            SELECT COALESCE(SUM(CASE WHEN purpose IN ('foreground_chat','foreground_other') THEN 1 ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN purpose IN ('background_followup','background_embedding','background_intent','background_scene') THEN 1 ELSE 0 END),0),
              COUNT(delivered_message_id),COALESCE(SUM(prompt_tokens),0),COALESCE(SUM(completion_tokens),0),
              COALESCE(SUM(total_tokens),0),COALESCE(SUM(CASE WHEN usage_status='unknown' THEN 1 ELSE 0 END),0)
            FROM api_model_calls WHERE model_id=$model AND started_at >= $start AND started_at < $end;
            """;
        summary.Parameters.AddWithValue("$model", modelId); summary.Parameters.AddWithValue("$start", start.ToUniversalTime().ToString("O"));
        summary.Parameters.AddWithValue("$end", end.ToUniversalTime().ToString("O"));
        int foreground, background, delivered, unknown; long prompt, completion, total;
        await using (var row = await summary.ExecuteReaderAsync(token))
        {
            await row.ReadAsync(token); foreground = row.GetInt32(0); background = row.GetInt32(1); delivered = row.GetInt32(2);
            prompt = row.GetInt64(3); completion = row.GetInt64(4); total = row.GetInt64(5); unknown = row.GetInt32(6);
        }
        await using var recent = connection.CreateCommand();
        recent.CommandText = """
            SELECT id,purpose,started_at,completed_at,outcome,usage_status,prompt_tokens,completion_tokens,
              total_tokens,error_code,delivered_message_id IS NOT NULL FROM api_model_calls
            WHERE model_id=$model ORDER BY started_at DESC,id DESC LIMIT 20;
            """;
        recent.Parameters.AddWithValue("$model", modelId); var calls = new List<ApiCallRecord>();
        await using var reader = await recent.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) calls.Add(new(reader.GetString(0), modelId, reader.GetString(1),
            DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture), reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
            reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetInt64(6),
            reader.IsDBNull(7) ? null : reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetInt64(8),
            reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetInt64(10) != 0));
        return new(foreground, background, delivered, prompt, completion, total, unknown, calls);
    }
}
