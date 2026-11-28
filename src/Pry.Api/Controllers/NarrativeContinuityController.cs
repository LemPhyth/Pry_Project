using Microsoft.AspNetCore.Mvc;
using Pry.Api.Narrative;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;

namespace Pry.Api.Controllers;

[ApiController, Route("api/v1/characters/{characterId}")]
public sealed class NarrativeContinuityController(NarrativeHost host, MemoryDatabase database,
    CompanionOperationCoordinator operations, TimeProvider? clock = null) : ControllerBase
{
    [HttpGet("narrative-continuity")]
    public Task<NarrativeContinuityResponse> Get(string characterId, CancellationToken token)
        => host.GetContinuityAsync(characterId, token);

    [HttpGet("narrative-cognitions")]
    public async Task<NarrativeCognitionPageResponse> Cognitions(string characterId, [FromQuery] string? kind = null,
        [FromQuery] string? cursor = null, [FromQuery] int limit = 40, CancellationToken token = default)
    {
        if (limit is < 1 or > 100 || cursor?.Length > 256 || kind?.Length > 40)
            throw new ApiValidationException("cursor", "无效的分页范围。");
        var snapshot = await host.GetContinuityAsync(characterId, token);
        if (snapshot.InstanceId.Length == 0) return new([], null);
        return await database.ListNarrativeCognitionsAsync(snapshot.InstanceId, kind, cursor, limit, token);
    }

    [HttpPut("narrative-life-policy")]
    public async Task<ActionResult<NarrativeLifePolicyResponse>> Life(string characterId,
        SaveNarrativeLifePolicyRequest request, CancellationToken token)
    {
        using var operation = await operations.EnterForegroundAsync(token);
        var snapshot = await host.EnsureCharacterContinuityAsync(characterId, token);
        var saved = await database.SaveNarrativeLifePolicyAsync(snapshot.InstanceId, request, token, (clock ?? TimeProvider.System).GetUtcNow());
        return saved is null ? Conflict(new NarrativeMutationResponse("conflict", "policy_changed", snapshot.LifePolicy.Revision, null)) : Ok(saved);
    }

    [HttpPut("narrative-state")]
    public async Task<ActionResult<NarrativeMutationResponse>> Edit(string characterId,
        EditNarrativeStateRequest request, CancellationToken token)
    {
        using var operation = await operations.EnterForegroundAsync(token);
        var before = await host.GetContinuityAsync(characterId, token);
        var snapshot = await host.EnsureCharacterContinuityAsync(characterId, token);
        // The pure read represents a not-yet-created state as revision zero. Bootstrap is part of this write.
        if (before.CanonRevision == 0 && request.ExpectedCanonRevision == 0 && request.ExpectedStateRevision == 0
            && snapshot.CanonRevision == 1 && snapshot.StateRevision == 0)
            request = request with { ExpectedCanonRevision = 1 };
        return Result(await database.EditNarrativeStateAsync(snapshot.InstanceId, request, token));
    }

    [HttpPost("narrative-state/{overlayId}/revert")]
    public async Task<ActionResult<NarrativeMutationResponse>> Revert(string characterId, string overlayId,
        RevertNarrativeStateRequest request, CancellationToken token)
    {
        using var operation = await operations.EnterForegroundAsync(token);
        var snapshot = await host.EnsureCharacterContinuityAsync(characterId, token);
        return Result(await database.RevertNarrativeStateAsync(snapshot.InstanceId, overlayId, request, token));
    }

    [HttpPost("narrative-cognitions/{cognitionId}/forget")]
    public Task<ActionResult<NarrativeMutationResponse>> Forget(string characterId, string cognitionId,
        MutateNarrativeCognitionRequest request, CancellationToken token) => Mutate(characterId, cognitionId, request, false, token);

    [HttpPost("narrative-cognitions/{cognitionId}/confirm")]
    public Task<ActionResult<NarrativeMutationResponse>> Confirm(string characterId, string cognitionId,
        MutateNarrativeCognitionRequest request, CancellationToken token) => Mutate(characterId, cognitionId, request, true, token);

    private async Task<ActionResult<NarrativeMutationResponse>> Mutate(string characterId, string cognitionId,
        MutateNarrativeCognitionRequest request, bool confirm, CancellationToken token)
    {
        using var operation = await operations.EnterForegroundAsync(token);
        var snapshot = await host.EnsureCharacterContinuityAsync(characterId, token);
        return Result(await database.MutateNarrativeCognitionAsync(snapshot.InstanceId, cognitionId, request, confirm, token));
    }

    private ActionResult<NarrativeMutationResponse> Result(NarrativeMutationResponse result) => result.Outcome switch
    {
        "conflict" => Conflict(result), "not_found" => NotFound(result),
        "invalid" or "ineligible" => BadRequest(result), _ => Ok(result)
    };
}
