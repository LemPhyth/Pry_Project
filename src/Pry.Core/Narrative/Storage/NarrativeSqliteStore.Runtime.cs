using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Pry.Core.Runtime;

namespace Pry.Core.Narrative.Storage;

public sealed partial class NarrativeSqliteStore
{
    public async Task<string?> ReadSceneAsync(CharacterInstanceId instanceId, string conversationId,
        CancellationToken token)
    {
        await using var command = Command("""
            SELECT narrative_prose FROM narrative_entries
            WHERE instance_id=$instance AND conversation_id=$conversation
              AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=narrative_entries.commit_id AND o.state<>1)
              AND NOT EXISTS(SELECT 1 FROM narrative_context_fence f
                WHERE f.commit_id=narrative_entries.commit_id AND f.memory_epoch <>
                  COALESCE((SELECT epoch FROM memory_scopes s WHERE s.scope_key=f.scope_key),0))
            ORDER BY expected_story_version DESC LIMIT 1;
            """, null);
        command.Parameters.AddWithValue("$instance", instanceId.Value);
        command.Parameters.AddWithValue("$conversation", conversationId);
        return await command.ExecuteScalarAsync(token) as string;
    }

    // The message and its delivered narrative segment share one SQLite transaction.
    public async Task<long?> DeliverRuntimeSegmentAsync(MemoryDatabase database, DeliveryPermission permission,
        int sequence, RuntimePlannedMessage message, CancellationToken token)
    {
        await using var transaction = await BeginAsync(token);
        if (!await ContinuityCanDeliverAsync(_connection!, transaction, permission.CommitToken!, token)) return null;
        // Only the actual provider call grants a background policy revision. Re-enable cannot revive an old result.
        await using (var callFence = Command("SELECT id FROM api_model_calls WHERE commit_id=$commit", transaction))
        {
            callFence.Parameters.AddWithValue("$commit", permission.CommitToken!);
            if (await callFence.ExecuteScalarAsync(token) is string callId &&
                !await MemoryDatabase.ApiCallCanCommitAsync(_connection!, transaction, callId, token)) return null;
        }
        await using(var scheduled=Command("SELECT intent_id FROM narrative_intent_execution WHERE result_commit_id=$commit",transaction))
        {
            scheduled.Parameters.AddWithValue("$commit",permission.CommitToken!);
            if(await scheduled.ExecuteScalarAsync(token) is string id &&
                !await IsScheduledSourceValidAsync(_connection!,transaction,id,token))return null;
        }
        await using (var intentFence = Command("""
            SELECT COUNT(*) FROM narrative_intent_execution x
            WHERE x.result_commit_id=$commit AND (x.state NOT IN ('prepared','sent') OR (x.source_kind='user_message' AND NOT EXISTS(
              SELECT 1 FROM messages m WHERE m.id=x.source_message_id AND m.conversation_id=x.conversation_id)));
            """, transaction))
        {
            intentFence.Parameters.AddWithValue("$commit",permission.CommitToken!);
            if(Convert.ToInt64(await intentFence.ExecuteScalarAsync(token)) != 0) return null;
        }
        await using var segment = Command("""
            SELECT text FROM narrative_outbox
            WHERE commit_id=$commit AND segment_index=$sequence AND state=0
              AND NOT EXISTS(SELECT 1 FROM narrative_context_fence f
                WHERE f.commit_id=$commit AND f.memory_epoch <>
                  COALESCE((SELECT epoch FROM memory_scopes s WHERE s.scope_key=f.scope_key),0));
            """, transaction);
        segment.Parameters.AddWithValue("$commit", permission.CommitToken!);
        segment.Parameters.AddWithValue("$sequence", sequence);
        if (!string.Equals(await segment.ExecuteScalarAsync(token) as string, message.Text, StringComparison.Ordinal))
            return null;
        var messageId = await database.CommitRuntimeBubbleInTransactionAsync(_connection!, transaction,
            permission, sequence, message, token);
        if (messageId is null) return null;
        await using var update = Command("""
            UPDATE narrative_outbox SET state=1, delivered_message_id=$message
            WHERE commit_id=$commit AND segment_index=$sequence AND state=0;
            """, transaction);
        update.Parameters.AddWithValue("$message", messageId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        update.Parameters.AddWithValue("$commit", permission.CommitToken!);
        update.Parameters.AddWithValue("$sequence", sequence);
        if (await update.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("Narrative delivery changed during atomic commit.");
        await using(var fulfilled=Command("""
            UPDATE narrative_intent_execution SET state='sent',last_reason='delivered',delivered_message_id=COALESCE(delivered_message_id,$message)
              WHERE result_commit_id=$commit AND state='prepared';
            UPDATE narrative_intents SET status=1 WHERE intent_id IN
              (SELECT intent_id FROM narrative_intent_execution WHERE result_commit_id=$commit AND state='sent');
            UPDATE narrative_intent_usage SET delivered_message_id=COALESCE(delivered_message_id,$message) WHERE intent_id IN
              (SELECT intent_id FROM narrative_intent_execution WHERE result_commit_id=$commit AND state='sent');
            UPDATE api_model_calls SET delivered_message_id=COALESCE(delivered_message_id,$message),outcome='delivered' WHERE commit_id=$commit;
            """,transaction))
        {
            fulfilled.Parameters.AddWithValue("$message",messageId.Value);
            fulfilled.Parameters.AddWithValue("$commit",permission.CommitToken!);
            await fulfilled.ExecuteNonQueryAsync(token);
        }
        await ActivateContinuityAsync(_connection!, transaction, permission.CommitToken!, token);
        await transaction.CommitAsync(token);
        return messageId;
    }

    public async Task CancelRuntimeSegmentsAsync(string commitId, int fromSequence, CancellationToken token)
    {
        await using var transaction = await BeginAsync(token);
        await using var command = Command("""
            UPDATE narrative_outbox SET state=2, cancel_reason='runtime_cancelled'
            WHERE commit_id=$commit AND segment_index >= $sequence AND state=0;
            UPDATE api_model_calls SET outcome='cancelled',error_code='runtime_cancelled'
            WHERE commit_id=$commit AND outcome='accepted' AND delivered_message_id IS NULL
              AND EXISTS(SELECT 1 FROM narrative_outbox WHERE commit_id=$commit AND state=2)
              AND NOT EXISTS(SELECT 1 FROM narrative_outbox WHERE commit_id=$commit AND state=0);
            INSERT OR IGNORE INTO narrative_invalidations
              SELECT commit_id,'runtime_cancelled',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_proposal_payload
              WHERE commit_id=$commit AND proposal_version=2
                AND EXISTS(SELECT 1 FROM narrative_outbox WHERE commit_id=$commit AND state=2)
                AND NOT EXISTS(SELECT 1 FROM narrative_outbox WHERE commit_id=$commit AND state IN(0,1));
            """, transaction);
        command.Parameters.AddWithValue("$commit", commitId);
        command.Parameters.AddWithValue("$sequence", fromSequence);
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task CancelInterruptedRuntimeSegmentsAsync(CancellationToken token)
    {
        await using var transaction = await BeginAsync(token);
        await using var command = Command("""
            UPDATE narrative_outbox SET state=2, cancel_reason='host_restarted'
            WHERE state=0;
            UPDATE api_model_calls SET outcome='interrupted',error_code='host_restarted'
            WHERE outcome='accepted' AND delivered_message_id IS NULL;
            INSERT OR IGNORE INTO narrative_invalidations
              SELECT p.commit_id,'host_restarted',strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM narrative_proposal_payload p
              WHERE p.proposal_version=2 AND EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=p.commit_id AND o.state=2)
                AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=p.commit_id AND o.state IN(0,1));
            """, transaction);
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }
}
