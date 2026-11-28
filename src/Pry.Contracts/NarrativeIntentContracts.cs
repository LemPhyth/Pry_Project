namespace Pry.Contracts;

public sealed record ScheduleNarrativeIntentRequest(long SourceMessageId,string IdempotencyKey,
    DateTimeOffset DueAtUtc,DateTimeOffset ExpiresAtUtc);
public sealed record NarrativeIntentResponse(string Id,string ConversationId,long? SourceMessageId,string Topic,
    DateTimeOffset DueAtUtc,DateTimeOffset ExpiresAtUtc,string State,string Reason,long? DeliveredMessageId)
{
    // Existing user follow-ups retain their numeric source; model-origin intents use null, never a fake message.
    public string SourceKind { get; init; } = "user_message";
    public string? SourceCommitId { get; init; }
}
