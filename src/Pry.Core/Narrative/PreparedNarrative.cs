namespace Pry.Core.Narrative;

/// <summary>A validated proposal awaiting the host's atomic commit. It grants no sending permission.</summary>
public sealed record PreparedNarrative(NarrativeRequest Request, NarrativeCommit Commit,
    IReadOnlyList<DeliverySegment> Segments)
{
    public long? MemoryRevision { get; init; }
    public string? DueIntentId { get; init; }
    public string? DueClaimToken { get; init; }
    public string? ModelCallId { get; init; }
    public long? CanonRevision { get; init; }
    public long? StateRevision { get; init; }
    public long? LifeRevision { get; init; }
    public IReadOnlyList<NarrativeSourceDependency> Dependencies { get; init; } = [];
}

public sealed record NarrativeSourceDependency(string Kind, string Id, long Revision);
