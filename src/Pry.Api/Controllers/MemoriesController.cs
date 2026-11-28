using Microsoft.AspNetCore.Mvc;
using Pry.Contracts;
using Pry.Api.Services;
using Pry.Core.Models;

namespace Pry.Api.Controllers;

[ApiController, Route("api/v1/memories")]
public sealed class MemoriesController(MemoryApplicationService service) : ControllerBase
{
    [HttpGet("page")] public Task<MemoryDetailsPageResponse> Page([FromQuery] string characterId,
        [FromQuery] long after = 0, [FromQuery] int limit = 40, [FromQuery] string? query = null,
        CancellationToken token = default) => service.PageAsync(characterId, after, limit, query, token);
    [HttpGet("details")] public Task<IReadOnlyList<MemoryDetailsResponse>> Details(
        [FromQuery] string characterId, CancellationToken token) => service.DetailsAsync(characterId, token);
    [HttpPost("clear")] public async Task<IActionResult> Clear(ClearMemoriesRequest request, CancellationToken token)
    { await service.ClearAsync(request, token); return NoContent(); }
    [HttpGet] public Task<IReadOnlyList<MemoryRecord>> List([FromQuery] string characterId, [FromQuery] string? query, CancellationToken token) => service.ListAsync(characterId, query, token);
    [HttpPost] public async Task<ActionResult<MemoryRecord>> Create(CreateMemoryRequest request, CancellationToken token)
    {
        var result = await service.CreateAsync(request, token); return Created($"/api/v1/memories/{result.Id}?characterId={Uri.EscapeDataString(result.CharacterId)}", result);
    }
    [HttpPut("{id:long}")] public Task<MemoryRecord> Update(long id, [FromQuery] string characterId, UpdateMemoryRequest request, CancellationToken token) => service.UpdateAsync(id, characterId, request, token);
    [HttpPost("{id:long}/confirm-keep")] public Task<MemoryDetailsResponse> ConfirmKeep(long id, [FromQuery] string characterId, CancellationToken token) => service.ConfirmKeepAsync(id, characterId, token);
    [HttpDelete("{id:long}")] public async Task<IActionResult> Delete(long id, [FromQuery] string characterId, CancellationToken token) { await service.DeleteAsync(id, characterId, token); return NoContent(); }
}
