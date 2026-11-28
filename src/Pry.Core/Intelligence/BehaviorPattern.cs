namespace Pry.Core.Intelligence;

/// <summary>Persistence record retained for SQLite schema compatibility and character cleanup.</summary>
public sealed record BehaviorPattern
{
    public required string BehaviorPatternId { get; init; }
    public required string CharacterInstanceId { get; init; }
    public required string Scenario { get; init; }
    public required ResponseIntent Strategy { get; init; }

    public double Confidence { get; set; } = 0.5;
    public long UsageCount { get; set; }
    public long SuccessCount { get; set; }
    public long FailureCount { get; set; }
    public double OutcomeAverage { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }

    public bool HasEvidence => SuccessCount + FailureCount >= MinimumObservationsToInfluence;

    public IReadOnlyList<string> EvaluatedTurnKeys { get; init; } = [];

    public const int MinimumObservationsToInfluence = 3;
    public const int EvaluatedTurnKeyWindow = 64;

    public IReadOnlyList<string> WithEvaluatedTurnKey(string turnKey) =>
        [.. EvaluatedTurnKeys.Skip(Math.Max(0, EvaluatedTurnKeys.Count - EvaluatedTurnKeyWindow + 1)), turnKey];
}

/// <summary>One recorded interaction retained for SQLite schema compatibility and character cleanup.</summary>
public sealed record BehaviorExperience(
    string CharacterInstanceId,
    string ConversationId,
    string TurnId,
    string Scenario,
    ResponseIntent Intent,
    InteractionOutcome Outcome,
    DateTimeOffset ObservedAt,
    string? FollowUpEvidence = null)
{
    public bool FeedbackIsExplicit { get; init; }
}

public enum InteractionOutcome
{
    Unknown,
    Continued,
    PositiveReaction,
    TopicShiftedAway,
    Corrected,
    Rejected,
    Silenced
}
