using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pry.Contracts;
using Pry.Core.Models;
using Pry.Core.Narrative;
using Pry.Core.Narrative.Storage;
using Pry.Api.Services;

namespace Pry.Api.Narrative;

public sealed partial class NarrativeHost
{
    public async Task<NarrativeContinuityResponse> GetContinuityAsync(string characterId, CancellationToken token)
    {
        if (!options.IsNarrator || options.ProposalVersion != 2)
            throw new InteractionRejectedException("narrator_v2_required", "此项需要第二阶段隔离叙事候选。");
        var character = runtime.Characters.SingleOrDefault(x => x.Id == characterId)
            ?? throw new ResourceNotFoundException("character", characterId);
        var existing = await database.FindNarrativeInstanceAsync(characterId, token);
        return existing is null ? new(characterId, "", 0, 0, null, null, null, [], [], [],
            new(0, false, 7200), new("not_initialized", "not_initialized", null, null, 0))
            : await database.GetNarrativeContinuityAsync(characterId, existing, token)
                ?? new(characterId, existing, 0, 0, null, null, null, [], [], [],
                    new(0, false, 7200), new("not_initialized", "not_initialized", null, null, 0));
    }

    public async Task<NarrativeContinuityResponse> EnsureCharacterContinuityAsync(string characterId, CancellationToken token)
    {
        if (!options.IsNarrator || options.ProposalVersion != 2)
            throw new InteractionRejectedException("narrator_v2_required", "此项需要第二阶段隔离叙事候选。");
        var character = runtime.Characters.SingleOrDefault(x => x.Id == characterId)
            ?? throw new ResourceNotFoundException("character", characterId);
        using var store = await OpenAsync(token);
        var instance = await store.RegisterInstanceAsync(new CharacterInstanceKey { LocalUserId = "local", CharacterId = characterId },
            CharacterInstanceId.Create("narrator-" + Guid.NewGuid().ToString("N")), InstanceProvenance.HostBound, cancellationToken: token);
        return await ReadContinuityAsync(character, instance.InstanceId.Value, token);
    }

    private async Task<NarrativeContinuityResponse> ReadContinuityAsync(CharacterDefinition character, string instance,
        CancellationToken token)
    {
        // Presentation edits (avatar/card label) do not rewrite the character's authored story constraints.
        var canonHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Version = 1, character.Id, character.Name, character.UserName, character.Identity, character.Personality,
            character.SpeechStyle, character.BehavioralRules, character.WorldFacts, character.InitialState,
            character.PromptMode, character.LegacySystemPrompt
        }))));
        await database.EnsureContinuityAsync(instance, canonHash, DateTimeOffset.UtcNow, token);
        return await database.GetNarrativeContinuityAsync(character.Id, instance, token)
            ?? throw new ResourceNotFoundException("character", character.Id);
    }

    private static IReadOnlyList<NarrativeContextUnit> BuildContinuityUnits(NarrativeContinuityResponse snapshot,
        IReadOnlyList<NarrativeCognitionResponse> cogs, string room)
    {
        var units = snapshot.Overlays.Where(x => x.Status == "active" && x.Source.Valid)
            .GroupBy(x => x.Domain).Select(g => g.MaxBy(x => x.AppliedStateRevision)!)
            .Select(x => new NarrativeContextUnit("overlay:" + x.Id, room,
                x.Domain == "relationship" ? "角色关系感受（不代表用户认可或约定）：" + x.Text : $"角色近况[{x.Domain}]：{x.Text}")).ToList();
        units.AddRange(cogs.Where(x => x.Status == "active" && x.Confidence >= .5 && x.Source.Valid)
            .Select(x => new NarrativeContextUnit("cognition:" + x.Id, room,
                $"角色认知[{x.Kind}/{x.Origin}]（仅角色立场，可错；不覆盖当前用户自述与有效用户资料）：{x.Text}")));
        units.AddRange(snapshot.Experiences.Where(x => x.Status == "active" && x.Source.Valid)
            .Select(x => new NarrativeContextUnit("experience:" + x.MessageId, room, "柔性表达参考（非事实/权限/固定台词）：" + x.Text)));
        return units;
    }

    private static IReadOnlyList<NarrativeSourceDependency> ContextDependencies(NarrativeContinuityResponse? snapshot,
        IReadOnlyList<NarrativeCognitionResponse> cogs, IEnumerable<long> messages,
        IReadOnlyList<NarrativeContextUnit> memory)
    {
        if (snapshot is null) return [];
        var result = messages.Distinct().Select(id => new NarrativeSourceDependency("message", id.ToString(), 1)).ToList();
        foreach (var unit in memory)
        {
            var parts = unit.SourceRef.Split(':');
            if (parts.Length == 3 && long.TryParse(parts[1], out _) && long.TryParse(parts[2].TrimStart('v'), out var revision))
                result.Add(new("memory", parts[1], revision));
        }
        foreach (var source in snapshot.Overlays.Where(x => x.Status == "active" && x.Source.Valid).Select(x => x.Source)
            .Concat(snapshot.Experiences.Where(x => x.Status == "active" && x.Source.Valid).Select(x => x.Source)))
            if (source.Kind == "narrative_commit") result.Add(new("commit", source.Id, source.Revision));
        foreach (var overlay in snapshot.Overlays.Where(x => x.Status == "active" && x.Source.Valid))
            result.Add(new("overlay", overlay.Id, overlay.Revision));
        foreach (var cog in cogs.Where(x => x.Status == "active" && x.Confidence >= .5 && x.Source.Valid))
        {
            result.Add(new("commit", cog.Source.Id, cog.Source.Revision));
            result.Add(new("cognition", cog.Id, cog.Revision));
        }
        foreach (var experience in snapshot.Experiences.Where(x => x.Status == "active" && x.Source.Valid))
            result.Add(new("feedback", experience.MessageId.ToString(), experience.FeedbackRevision));
        return result.Distinct().ToArray();
    }
}
