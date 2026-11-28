namespace Pry.Core.Narrative;

/// <summary>Host-selected model protocol metadata; identities and versions are never supplied by the model.</summary>
public sealed record NarrativeContinuityProposal(int ProposalVersion,
    IReadOnlyList<NarrativeStateChange> Changes);

/// <summary>A qualitative suggestion, subject to Canon/source/state CAS at the atomic host commit.</summary>
public sealed record NarrativeStateChange(string Domain, string Text);

public static class NarrativeStateDomains
{
    public const string Scene = "scene";
    public const string Mood = "mood";
    public const string Motive = "motive";
    public const string Relationship = "relationship";
    public static bool IsKnown(string value) => value is Scene or Mood or Motive or Relationship;
}
