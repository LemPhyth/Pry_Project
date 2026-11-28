using Pry.Api.Services;

namespace Pry.Api.Narrative;

public sealed class ReplyEngineOptions(IConfiguration configuration)
{
    public string Mode { get; } = ReadMode(configuration);
    public bool IsNarrator => Mode == "narrator";
    public int ProposalVersion { get; } = ReadProposalVersion(configuration);

    private static int ReadProposalVersion(IConfiguration configuration)
    {
        var version = configuration.GetValue<int?>("Pry:NarrativeProposalVersion") ?? 1;
        if (version is not (1 or 2)) throw new InvalidOperationException("Unsupported narrative proposal version.");
        return version;
    }

    private static string ReadMode(IConfiguration configuration)
    {
        var mode = configuration["Pry:ReplyEngine"] ?? "legacy";
        if (mode is not ("legacy" or "legacy-scene" or "narrator"))
            throw new InvalidOperationException("Pry:ReplyEngine must be legacy, legacy-scene or narrator.");
        if (mode != "legacy" && (string.IsNullOrWhiteSpace(configuration["Pry:DataDirectory"]) ||
            !configuration.GetValue<bool>("Pry:ExperimentalNarrator")))
            throw new InvalidOperationException("Experimental engines require an explicit data directory and Pry:ExperimentalNarrator=true.");
        var data = RuntimeDescriptorService.ResolveDataDirectory(configuration);
        var official = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PryCompanion");
        if (mode != "legacy" && string.Equals(Path.GetFullPath(data).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(official), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use a separate data directory for experimental engines.");
        return mode;
    }
}
