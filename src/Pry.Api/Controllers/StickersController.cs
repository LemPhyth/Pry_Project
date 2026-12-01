using Microsoft.AspNetCore.Mvc;
using Pry.Contracts;
using Pry.Api.Services;

namespace Pry.Api.Controllers;

[ApiController, Route("api/v1/stickers")]
public sealed class StickersController(StickerApplicationService service) : ControllerBase
{
    [HttpGet] public IReadOnlyList<StickerResponse> List() => service.List();
    [HttpGet("packs")] public StickerPacksResponse ListPacks() => service.ListPacks();
    [HttpPost("packs")] public Task<StickerPacksResponse> CreatePack(CreateStickerPackRequest request, CancellationToken token) => service.CreatePackAsync(request, token);
    [HttpPut("packs/{name}")] public Task<StickerPacksResponse> RenamePack(string name, RenameStickerPackRequest request, CancellationToken token) => service.RenamePackAsync(name, request, token);
    [HttpDelete("packs/{name}")] public Task<StickerPacksResponse> DeletePack(string name, CancellationToken token) => service.DeletePackAsync(name, token);
    [HttpGet("builtin-info")] public BuiltInStickersInfoResponse GetBuiltInInfo() => service.GetBuiltInInfo();
    [HttpPost] public async Task<ActionResult<StickerResponse>> Import(ImportStickerRequest request, CancellationToken token)
    {
        var result = await service.ImportAsync(request, token); return Created($"/api/v1/stickers/{result.Id}", result);
    }
    [HttpPost("builtin/import")] public async Task<ActionResult<StickerResponse>> ImportBuiltIn(ImportStickerRequest request, CancellationToken token)
    {
        var result = await service.ImportBuiltInAsync(request, token); return Created($"/api/v1/stickers/{result.Id}", result);
    }
    [HttpPost("describe-motion")] public Task<DescribeStickerMotionResponse> DescribeMotion(DescribeStickerMotionRequest request, CancellationToken token) => service.DescribeMotionAsync(request, token);
    [HttpPost("reload")] public Task<IReadOnlyList<StickerResponse>> Reload(CancellationToken token) => service.ReloadAsync(token);
    [HttpPut("{id}")] public Task<StickerResponse> Update(string id, UpdateStickerRequest request, CancellationToken token) => service.UpdateAsync(id, request, token);
    [HttpDelete("{id}")] public async Task<IActionResult> Delete(string id, CancellationToken token) { await service.DeleteAsync(id, token); return NoContent(); }
    [HttpGet("{id}/content")]
    public IActionResult Download(string id)
    {
        var sticker = service.Get(id);
        var contentType = Path.GetExtension(sticker.FilePath).ToLowerInvariant() switch { ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", _ => "image/jpeg" };
        return File(new FileStream(sticker.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read), contentType, enableRangeProcessing: true);
    }
}
