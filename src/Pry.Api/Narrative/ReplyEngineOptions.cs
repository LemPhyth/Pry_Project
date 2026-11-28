namespace Pry.Api.Narrative;

public sealed class ReplyEngineOptions(IConfiguration configuration)
{
    public string Mode { get; } = ReadMode(configuration);
    public bool IsNarrator => true;
    public int ProposalVersion { get; } = ReadProposalVersion(configuration);
    public bool ExplicitProposalVersion { get; } = configuration.GetValue<int?>("Pry:NarrativeProposalVersion") is not null;

    private static int ReadProposalVersion(IConfiguration configuration)
    {
        var version = configuration.GetValue<int?>("Pry:NarrativeProposalVersion") ?? 2;
        if (version is not (1 or 2)) throw new InvalidOperationException("Unsupported narrative proposal version.");
        return version;
    }

    private static string ReadMode(IConfiguration configuration)
    {
        var mode = configuration["Pry:ReplyEngine"] ?? "narrator";
        if (!string.Equals(mode, "narrator", StringComparison.Ordinal))
            throw new InvalidOperationException("Pry:ReplyEngine only supports narrator (legacy chain retired in HDS-010).");
        return mode;
    }
}
