using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Pry.Api.Tests;

/// <summary>
/// HDS-010 打包形状门：直接读取盘上已编译（或 PRY_PUBLISH_DIR 发布目录中）的 PE/CLR 元数据，
/// 断言已退役旧主链类型在 Pry.Core.dll / Pry.Api.dll / Pry.App.dll 中零命中，
/// 并用同一扫描器对 Narrator v2 / PryMessengerWindow 做正向探针，证明扫描器真正读到了类型表。
/// </summary>
public sealed class LegacyChainRetirementAssemblyGateTests
{
    private static readonly IReadOnlyDictionary<string, string[]> BannedLegacyTypesByAssembly =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Pry.Core.dll"] =
            [
                "Pry.Core.Conversation.ConversationService",
                "Pry.Core.TurnTaking.ConversationTurnManager",
                "Pry.Core.TurnTaking.ReplyPlanner",
                "Pry.Core.TurnTaking.ModelReplyFormat",
                "Pry.Core.TurnTaking.VisibleReply",
                "Pry.Core.Runtime.TurnScheduler",
                "Pry.Core.Runtime.ReplyNecessityScorer",
                "Pry.Core.Runtime.ReplyNecessityTurnGate",
                "Pry.Core.Runtime.FrequencyThresholdTurnGate",
                "Pry.Core.Runtime.MessageIntervalStats",
                "Pry.Core.Runtime.IdleBackoffController",
                "Pry.Core.Runtime.TransitionalReplyAdvisor",
                "Pry.Core.Runtime.SilentReplyAdvisor",
                "Pry.Core.Intelligence.BehaviorPlanner",
                "Pry.Core.Intelligence.ReplyGenerationRenderer",
                "Pry.Core.Intelligence.CharacterIntelligenceService",
                "Pry.Core.Intelligence.CharacterStateService",
                "Pry.Core.Intelligence.SituationReader",
                "Pry.Core.Expression.ExpressionService",
                "Pry.Core.Expression.ExpressionLearner",
                "Pry.Core.Expression.ExpressionSelector",
                "Pry.Core.Expression.ExpressionRetriever",
                "Pry.Core.Expression.ExpressionProtocolParser",
            ],
            ["Pry.Api.dll"] =
            [
                "Pry.Api.Runtime.CharacterIntelligenceGateway",
                "Pry.Api.Runtime.CharacterIntelligenceOutputSink",
                "Pry.Api.Runtime.ReplyPlannerComposer",
                "Pry.Api.Services.ProactiveScheduler",
                "Pry.Api.Services.ProactiveMessageGenerator",
                "Pry.Api.Services.ExpressionDrainService",
            ],
            ["Pry.App.dll"] =
            [
                "Pry.App.MainWindow",
                "Pry.App.Services.RemoteConversationTurnManager",
            ],
        };

    private static readonly IReadOnlyDictionary<string, string> PositiveProbesByAssembly =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Pry.Core.dll"] = "Pry.Core.Narrative.NarrativeRoundRunner",
            ["Pry.Api.dll"] = "Pry.Api.Narrative.NarrativeHost",
            ["Pry.App.dll"] = "Pry.App.PryMessengerWindow",
        };

    [Fact]
    public void Compiled_or_published_assemblies_contain_active_narrator_types_and_zero_retired_legacy_types()
    {
        var publishDir = Environment.GetEnvironmentVariable("PRY_PUBLISH_DIR");
        var failures = new List<string>();

        foreach (var (assemblyName, bannedTypes) in BannedLegacyTypesByAssembly)
        {
            var assemblyPath = ResolveAssemblyPath(assemblyName, publishDir);
            Assert.True(File.Exists(assemblyPath), $"缺少待检程序集：{assemblyPath}");

            var definedTypes = ReadDefinedTypeFullNames(assemblyPath);

            // 正向探针：确保 MetadataReader 确实读出了真实类型表，避免空集合造成假绿。
            var positiveProbe = PositiveProbesByAssembly[assemblyName];
            Assert.Contains(positiveProbe, definedTypes);

            foreach (var banned in bannedTypes)
            {
                if (definedTypes.Contains(banned))
                    failures.Add($"{assemblyName}: 仍包含已退役旧链类型 {banned}");
            }
        }

        Assert.True(failures.Count == 0,
            $"发现 {failures.Count} 个未退役旧主链类型：\n" + string.Join('\n', failures));
    }

    private static string ResolveAssemblyPath(string assemblyName, string? publishDir)
    {
        if (!string.IsNullOrWhiteSpace(publishDir))
            return Path.Combine(publishDir, assemblyName);

        var local = Path.Combine(AppContext.BaseDirectory, assemblyName);
        if (File.Exists(local)) return local;

        var repoRoot = RepositoryRoot();
        var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        var projectName = Path.GetFileNameWithoutExtension(assemblyName);
        return Path.Combine(repoRoot, "src", projectName, "bin", config, "net10.0", assemblyName);
    }

    private static HashSet<string> ReadDefinedTypeFullNames(string assemblyPath)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var metadata = peReader.GetMetadataReader();
        foreach (var handle in metadata.TypeDefinitions)
        {
            var definition = metadata.GetTypeDefinition(handle);
            var name = metadata.GetString(definition.Name);
            var ns = metadata.GetString(definition.Namespace);
            var fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            names.Add(fullName);
        }
        return names;
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Pry.slnx"))) return dir.FullName;
        throw new InvalidOperationException("无法定位仓库根目录。");
    }
}
