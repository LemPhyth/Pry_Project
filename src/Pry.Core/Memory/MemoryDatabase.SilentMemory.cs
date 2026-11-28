using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pry.Core.Models;

namespace Pry.Core.Memory;

public sealed partial class MemoryDatabase
{
    /// <summary>
    /// A committed foreground silence can consume real user facts without delivering speech.
    /// Reuse the registered runtime provenance and the normal durable extraction queue; do not
    /// invent an assistant message or grant expression-learning delivery eligibility.
    /// </summary>
    public async Task CompleteNarrativeSilentMemoryInTransactionAsync(SqliteConnection connection,
        SqliteTransaction transaction, long planId, string commitId, CancellationToken token)
    {
        MemoryScope? scope = null; long[] inputs = []; long epoch = 0; string conversation = "";
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT s.scope_key,s.character_id,s.input_ids,s.epoch,p.conversation_id
                FROM memory_turn_sources s JOIN reply_plans p ON p.id=s.plan_id
                JOIN narrative_entries n ON n.commit_id=p.commit_token AND n.conversation_id=p.conversation_id
                WHERE p.id=$id AND p.commit_token=$commit AND p.source=$source
                  AND p.status='completed' AND p.planned_count=0
                  AND NOT EXISTS(SELECT 1 FROM planned_messages WHERE reply_plan_id=p.id)
                  AND NOT EXISTS(SELECT 1 FROM narrative_invalidations WHERE commit_id=n.commit_id);
                """;
            command.Parameters.AddWithValue("$id", planId);
            command.Parameters.AddWithValue("$commit", commitId);
            command.Parameters.AddWithValue("$source", MessageSources.ModelReply);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
            {
                scope = new(reader.GetString(0), reader.GetString(1));
                inputs = JsonSerializer.Deserialize<long[]>(reader.GetString(2)) ?? [];
                epoch = reader.GetInt64(3); conversation = reader.GetString(4);
            }
        }
        if (scope is null || inputs.Length == 0) return;
        await SqliteMemoryRepository.RecordCompletedAsync(connection, transaction,
            new(scope, conversation, $"plan:{planId}", inputs, []), epoch, token);
        await using var cleanup = connection.CreateCommand(); cleanup.Transaction = transaction;
        cleanup.CommandText = "DELETE FROM memory_turn_sources WHERE plan_id=$id";
        cleanup.Parameters.AddWithValue("$id", planId);
        await cleanup.ExecuteNonQueryAsync(token);
    }
}
