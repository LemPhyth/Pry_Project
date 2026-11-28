using Microsoft.Data.Sqlite;

namespace Pry.Core.Narrative.Storage;

public sealed record ScheduledNarrativeIntent(string Id, string ConversationId, string CharacterId,
    long? SourceMessageId, string SourceCommitId, string Topic, DateTimeOffset DueAt,
    DateTimeOffset ExpiresAt, string State, string Reason, string? ResultCommitId, long? DeliveredMessageId,
    string SourceKind = "user_message", string? ClaimToken = null);

public sealed partial class NarrativeSqliteStore
{
    public async Task<ScheduledNarrativeIntent?> RegisterFollowupAsync(string conversationId, long messageId,
        string requestKey, DateTimeOffset due, DateTimeOffset expires, CancellationToken token)
    {
        await using var tx = await BeginAsync(token);
        await using var existing = Command("SELECT intent_id FROM narrative_intent_execution WHERE conversation_id=$c AND request_key=$key", tx);
        existing.Parameters.AddWithValue("$c", conversationId); existing.Parameters.AddWithValue("$key", requestKey);
        if (await existing.ExecuteScalarAsync(token) is string id)
        {
            await tx.RollbackAsync(token);
            return (await ListScheduledAsync(conversationId, token, intentId:id)).FirstOrDefault();
        }
        await using var source = Command("""
            SELECT e.commit_id,e.instance_id,m.content FROM messages m
            JOIN narrative_input_messages s ON s.message_id=CAST(m.id AS TEXT) AND s.conversation_id=m.conversation_id
            JOIN narrative_entries e ON e.commit_id=s.commit_id AND e.conversation_id=m.conversation_id
            JOIN character_instance ci ON ci.instance_id=e.instance_id
            JOIN conversations c ON c.id=e.conversation_id AND c.character_id=ci.character_id
            WHERE m.id=$message AND m.conversation_id=$c AND m.role='user'
              AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=e.commit_id AND o.state<>1)
              AND (EXISTS(SELECT 1 FROM narrative_commit_state cs JOIN narrative_continuity_state s ON s.instance_id=cs.instance_id
                      WHERE cs.commit_id=e.commit_id AND cs.canon_revision=s.canon_revision)
                OR (NOT EXISTS(SELECT 1 FROM narrative_commit_state cs WHERE cs.commit_id=e.commit_id)
                  AND NOT EXISTS(SELECT 1 FROM narrative_context_fence f WHERE f.commit_id=e.commit_id
                    AND f.memory_epoch<>COALESCE((SELECT epoch FROM memory_scopes ms WHERE ms.scope_key=f.scope_key),0))))
              AND NOT EXISTS(SELECT 1 FROM narrative_invalidations v WHERE v.commit_id=e.commit_id)
            ORDER BY e.expected_story_version DESC LIMIT 1;
            """, tx);
        source.Parameters.AddWithValue("$message", messageId); source.Parameters.AddWithValue("$c", conversationId);
        string commit, instance, topic;
        await using (var reader = await source.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return null;
            commit=reader.GetString(0); instance=reader.GetString(1); topic=reader.GetString(2);
        }
        await using var capacity = Command("SELECT COUNT(*) FROM narrative_intent_execution WHERE state IN ('pending','evaluating','prepared')", tx);
        if (Convert.ToInt64(await capacity.ExecuteScalarAsync(token)) >= 64)
            throw new NarrativeIntentCapacityException();
        id = "followup-" + Guid.NewGuid().ToString("N");
        await using var create = Command("""
            INSERT INTO narrative_intents(intent_id,instance_id,topic,status,source_commit_id,
              earliest_due_at_utc,latest_due_at_utc,proactive_send_permitted)
            VALUES($id,$instance,$topic,0,$commit,$due,$expires,1);
            INSERT INTO narrative_intent_execution(intent_id,conversation_id,source_message_id,request_key,next_check_at)
            VALUES($id,$c,$message,$key,$due);
            """, tx);
        foreach(var (name,value) in new (string,object)[]{("$id",id),("$instance",instance),("$topic",topic),
            ("$commit",commit),("$due",due.ToString("O")),("$expires",expires.ToString("O")),("$c",conversationId),
            ("$message",messageId),("$key",requestKey)}) create.Parameters.AddWithValue(name,value);
        await create.ExecuteNonQueryAsync(token); await tx.CommitAsync(token);
        return (await ListScheduledAsync(conversationId, token, intentId:id)).Single();
    }

    public async Task<IReadOnlyList<ScheduledNarrativeIntent>> ListScheduledAsync(string? conversationId, CancellationToken token,
        bool pendingOnly=false, string? intentId=null, string? requestKey=null)
    {
        await using var command=Command("""
            SELECT i.intent_id,x.conversation_id,c.character_id,x.source_message_id,i.source_commit_id,
              i.topic,i.earliest_due_at_utc,i.latest_due_at_utc,x.state,x.last_reason,x.result_commit_id,x.delivered_message_id,
              x.source_kind,x.claim_token
            FROM narrative_intents i JOIN narrative_intent_execution x ON x.intent_id=i.intent_id
            JOIN conversations c ON c.id=x.conversation_id
            WHERE ($c IS NULL OR x.conversation_id=$c) AND ($pending=0 OR x.state='pending')
              AND ($id IS NULL OR x.intent_id=$id) AND ($key IS NULL OR x.request_key=$key)
            ORDER BY CASE WHEN $pending=1 THEN COALESCE((SELECT MAX(y.started_at)
              FROM narrative_intent_execution y WHERE y.conversation_id=x.conversation_id),'') END,
              CASE WHEN $pending=1 THEN i.earliest_due_at_utc END,i.earliest_due_at_utc DESC,i.intent_id LIMIT 256;
            """,null);
        command.Parameters.AddWithValue("$c",(object?)conversationId??DBNull.Value);
        command.Parameters.AddWithValue("$pending",pendingOnly?1:0);
        command.Parameters.AddWithValue("$id",(object?)intentId??DBNull.Value);
        command.Parameters.AddWithValue("$key",(object?)requestKey??DBNull.Value);
        List<ScheduledNarrativeIntent> result=[];
        await using var reader=await command.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token)) result.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),
            reader.IsDBNull(3)?null:reader.GetInt64(3),reader.GetString(4),reader.GetString(5),DateTimeOffset.Parse(reader.GetString(6)),
            DateTimeOffset.Parse(reader.GetString(7)),reader.GetString(8),reader.GetString(9),
            reader.IsDBNull(10)?null:reader.GetString(10),reader.IsDBNull(11)?null:reader.GetInt64(11),
            reader.GetString(12),reader.IsDBNull(13)?null:reader.GetString(13)));
        return result;
    }

    public async Task<bool> ClaimScheduledAsync(string id, DateTimeOffset now, CancellationToken token,
        string? claimToken = null)
    {
        await using var tx=await BeginAsync(token);
        if(!await IsScheduledSourceValidAsync(_connection!,tx,id,token))return false;
        await using var command=Command("""
            UPDATE narrative_intent_execution SET state='evaluating',started_at=$now,last_reason='evaluating',claim_token=$claim
            WHERE intent_id=$id AND state='pending' AND next_check_at<=$now
              AND EXISTS(SELECT 1 FROM narrative_intents i WHERE i.intent_id=$id AND i.status=0 AND i.latest_due_at_utc>$now);
            """,tx);
        command.Parameters.AddWithValue("$id",id); command.Parameters.AddWithValue("$now",now.ToString("O"));
        command.Parameters.AddWithValue("$claim",claimToken??Guid.NewGuid().ToString("N"));
        var claimed=await command.ExecuteNonQueryAsync(token)==1;
        if(claimed)
        {
            command.CommandText="""
                INSERT INTO narrative_intent_usage(intent_id,character_id,started_at)
                  SELECT x.intent_id,c.character_id,x.started_at FROM narrative_intent_execution x
                  JOIN narrative_intents i ON i.intent_id=x.intent_id
                  JOIN character_instance c ON c.instance_id=i.instance_id WHERE x.intent_id=$id;
                """;
            await command.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        return claimed;
    }

    public Task<bool> IsScheduledSourceValidAsync(string id,CancellationToken token)=>
        IsScheduledSourceValidAsync(_connection!,null,id,token);

    public static async Task<bool> IsScheduledSourceValidAsync(SqliteConnection connection,
        SqliteTransaction? transaction,string id,CancellationToken token)
    {
        await using var command=connection.CreateCommand();command.Transaction=transaction;
        command.CommandText="""
            SELECT COUNT(*) FROM narrative_intent_execution x JOIN narrative_intents i ON i.intent_id=x.intent_id
            JOIN narrative_entries e ON e.commit_id=i.source_commit_id AND e.conversation_id=x.conversation_id
            JOIN character_instance ci ON ci.instance_id=i.instance_id AND ci.instance_id=e.instance_id
            JOIN conversations c ON c.id=x.conversation_id AND c.character_id=ci.character_id
            WHERE x.intent_id=$id
              AND (x.source_kind IN ('narrative_commit','scene') AND x.source_message_id IS NULL OR
                x.source_kind='user_message' AND EXISTS(SELECT 1 FROM messages m
                  JOIN narrative_input_messages input ON input.commit_id=e.commit_id AND input.message_id=CAST(m.id AS TEXT)
                    AND input.conversation_id=x.conversation_id
                  WHERE m.id=x.source_message_id AND m.conversation_id=x.conversation_id AND m.role='user'))
              AND (x.source_kind<>'scene' OR EXISTS(SELECT 1 FROM narrative_life_cursor cursor
                WHERE cursor.instance_id=i.instance_id AND cursor.source_commit_id=i.source_commit_id
                  AND cursor.last_intent_id=x.intent_id))
              AND NOT EXISTS(SELECT 1 FROM conversation_deletion_fence d WHERE d.conversation_id=x.conversation_id)
              AND NOT EXISTS(SELECT 1 FROM narrative_invalidations v WHERE v.commit_id=e.commit_id)
              AND NOT EXISTS(SELECT 1 FROM narrative_outbox o WHERE o.commit_id=e.commit_id AND o.state<>1)
              AND (EXISTS(SELECT 1 FROM narrative_commit_state cs JOIN narrative_continuity_state s ON s.instance_id=cs.instance_id
                      WHERE cs.commit_id=e.commit_id AND cs.canon_revision=s.canon_revision)
                OR (x.source_kind='user_message' AND NOT EXISTS(SELECT 1 FROM narrative_commit_state cs WHERE cs.commit_id=e.commit_id)
                  AND NOT EXISTS(SELECT 1 FROM narrative_context_fence f WHERE f.commit_id=e.commit_id
                    AND f.memory_epoch<>COALESCE((SELECT epoch FROM memory_scopes ms WHERE ms.scope_key=f.scope_key),0))));
            """;
        command.Parameters.AddWithValue("$id",id);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token))==1;
    }

    public async Task SetScheduledOutcomeAsync(string id,string state,string reason,DateTimeOffset nextCheck,CancellationToken token,
        string? expectedClaimToken = null)
    {
        await using var tx=await BeginAsync(token);
        await using var command=Command("""
            UPDATE narrative_intent_execution SET state=$state,last_reason=$reason,next_check_at=$next
            WHERE intent_id=$id AND state IN ('pending','evaluating','prepared')
              AND ($claim IS NULL OR claim_token=$claim) AND ($state<>'pending' OR state='pending');
            UPDATE narrative_intents SET status=$status WHERE intent_id=$id
              AND EXISTS(SELECT 1 FROM narrative_intent_execution x WHERE x.intent_id=$id AND x.state=$state);
            """,tx);
        command.Parameters.AddWithValue("$id",id); command.Parameters.AddWithValue("$state",state);
        command.Parameters.AddWithValue("$claim",(object?)expectedClaimToken??DBNull.Value);
        command.Parameters.AddWithValue("$reason",reason); command.Parameters.AddWithValue("$next",nextCheck.ToString("O"));
        command.Parameters.AddWithValue("$status",state=="pending"?0:state=="expired"?3:state is "advanced" or "sent" or "silent"?5:2);
        await command.ExecuteNonQueryAsync(token); await tx.CommitAsync(token);
    }

    public async Task<(int Attempts,DateTimeOffset? LastAttempt,long? LastSent,int SentToday)> ScheduledUsageAsync(string characterId,
        DateTimeOffset dayStart,CancellationToken token)
    {
        await using var cmd=Command("""
            SELECT SUM(CASE WHEN x.started_at >= $day THEN 1 ELSE 0 END),MAX(x.started_at),MAX(x.delivered_message_id),
              SUM(CASE WHEN x.started_at >= $day AND x.delivered_message_id IS NOT NULL THEN 1 ELSE 0 END)
            FROM narrative_intent_usage x WHERE x.character_id=$character;
            """,null);
        cmd.Parameters.AddWithValue("$day",dayStart.ToString("O"));cmd.Parameters.AddWithValue("$character",characterId);
        await using var reader=await cmd.ExecuteReaderAsync(token); await reader.ReadAsync(token);
        return (reader.IsDBNull(0)?0:reader.GetInt32(0),reader.IsDBNull(1)?null:DateTimeOffset.Parse(reader.GetString(1)),
            reader.IsDBNull(2)?null:reader.GetInt64(2),reader.IsDBNull(3)?0:reader.GetInt32(3));
    }

    public async Task RecoverScheduledAsync(CancellationToken token)
    {
        await using var command=Command("""
            UPDATE narrative_intent_execution SET state='cancelled',last_reason='host_restarted'
              WHERE state IN ('evaluating','prepared');
            UPDATE narrative_intents SET status=2 WHERE intent_id IN
              (SELECT intent_id FROM narrative_intent_execution WHERE state='cancelled');
            """,null);
        await command.ExecuteNonQueryAsync(token);
    }
}

public sealed class NarrativeIntentCapacityException : Exception;
