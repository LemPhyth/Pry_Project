namespace Pry.Api.Narrative;

public sealed class ReplyEngineOptions(IConfiguration configuration)
{
    public string Mode { get; } = ReadMode(configuration);
    public bool IsNarrator => Mode == "narrator";
    public int ProposalVersion { get; } = ReadProposalVersion(configuration);

    private static int ReadProposalVersion(IConfiguration configuration)
    {
        var version = configuration.GetValue<int?>("Pry:NarrativeProposalVersion") ?? 2;
        if (version is not (1 or 2)) throw new InvalidOperationException("Unsupported narrative proposal version.");
        return version;
    }

    private static string ReadMode(IConfiguration configuration)
    {
        var mode = configuration["Pry:ReplyEngine"] ?? "narrator";
        if (mode is not ("legacy" or "legacy-scene" or "narrator"))
            throw new InvalidOperationException("Pry:ReplyEngine must be legacy, legacy-scene or narrator.");
        return mode;
    }
}
