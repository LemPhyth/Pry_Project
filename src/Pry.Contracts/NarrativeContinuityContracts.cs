namespace Pry.Contracts;

public sealed record NarrativeSourceResponse(string Kind, string Id, string? ConversationId,
    long? MessageId, long Revision, bool Valid);
public sealed record NarrativeOverlayResponse(string Id, string Domain, string Text, string Status,
    long Revision, long AppliedStateRevision, NarrativeSourceResponse Source, bool CanRevert);
public sealed record NarrativeCognitionResponse(string Id, string Kind, string Origin, string Text,
    string Status, long Revision, double Confidence, NarrativeSourceResponse Source);
public sealed record NarrativeCognitionPageResponse(IReadOnlyList<NarrativeCognitionResponse> Items,
    string? NextCursor);
public sealed record MemoryDetailsPageResponse(IReadOnlyList<MemoryDetailsResponse> Items, long? NextCursor);
public sealed record NarrativeExperienceResponse(long MessageId, string Text, string Status,
    long Revision, NarrativeSourceResponse Source)
{
    public long FeedbackRevision { get; init; }
}
public sealed record NarrativeInheritanceResponse(string Item, string Outcome, string Reason);
public sealed record NarrativeLifePolicyResponse(long Revision, bool Enabled, int SceneIntervalSeconds);
public sealed record NarrativeLifeStatusResponse(string State, string Reason, DateTimeOffset? LastAdvancedAtUtc,
    DateTimeOffset? NextEvaluationAtUtc, int PendingIntents);
public sealed record NarrativeContinuityResponse(string CharacterId, string InstanceId,
    long CanonRevision, long StateRevision, string? Scene, string? Mood, string? Motive,
    IReadOnlyList<NarrativeOverlayResponse> Overlays, IReadOnlyList<NarrativeExperienceResponse> Experiences,
    IReadOnlyList<NarrativeInheritanceResponse> Inheritance, NarrativeLifePolicyResponse LifePolicy,
    NarrativeLifeStatusResponse LifeStatus);
public sealed record SaveNarrativeLifePolicyRequest(long ExpectedRevision, bool Enabled = false,
    int SceneIntervalSeconds = 7200, string? IdempotencyKey = null);
public sealed record EditNarrativeStateRequest(long ExpectedCanonRevision, long ExpectedStateRevision,
    string Domain, string Text, string IdempotencyKey);
public sealed record RevertNarrativeStateRequest(long ExpectedCanonRevision, long ExpectedStateRevision,
    long ExpectedSourceRevision, string IdempotencyKey);
public sealed record MutateNarrativeCognitionRequest(long ExpectedRevision, string IdempotencyKey);
public sealed record NarrativeMutationResponse(string Outcome, string Reason, long Revision, string? Id);
public sealed record NarrativeFeedbackStateResponse(long MessageId, bool Eligible, string Reason,
    string State, long Revision, long SourceRevision);
public sealed record RevokeNarrativeFeedbackRequest(long ExpectedRevision, string IdempotencyKey);
