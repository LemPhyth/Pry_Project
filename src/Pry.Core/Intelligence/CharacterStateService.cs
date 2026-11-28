namespace Pry.Core.Intelligence;

/// <summary>Flat persistence record retained for SQLite schema compatibility and character cleanup.</summary>
public sealed record CharacterStateRecord
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string CharacterId { get; init; }
    public required string UserId { get; init; }

    public double Familiarity { get; init; } = 0.12;
    public double Trust { get; init; } = 0.35;
    public double Closeness { get; init; } = 0.10;
    public double SharedContextStrength { get; init; }
    public long ExchangeCount { get; init; }
    public DateTimeOffset? LastExchangeAt { get; init; }
    public int RepairsAccepted { get; init; }
    public double BoundaryFriction { get; init; }
    public long StateVersion { get; init; }

    public double Valence { get; init; } = 0.15;
    public double Arousal { get; init; } = 0.45;
    public double Interest { get; init; } = 0.20;
    public double Fatigue { get; init; } = 0.10;
    public double Irritation { get; init; }
    public DateTimeOffset MoodUpdatedAt { get; init; }
    public double BaselineValence { get; init; } = 0.15;
    public double BaselineArousal { get; init; } = 0.45;
}
