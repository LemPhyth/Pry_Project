using Microsoft.AspNetCore.Mvc;
using Pry.Contracts;
using Pry.Api.Services;

namespace Pry.Api.Controllers;

[ApiController, Route("api/v1")]
public sealed class ConfigurationController(ConfigurationApplicationService service) : ControllerBase
{
    [HttpGet("characters")] public IReadOnlyList<CharacterSummaryResponse> Characters() => service.ListCharacters();
    [HttpGet("characters/{id}")] public CharacterResponse Character(string id) => service.GetCharacter(id);
    [HttpPost("characters")] public async Task<ActionResult<CharacterResponse>> CreateCharacter(SaveCharacterRequest request, CancellationToken token)
    {
        var result = await service.CreateCharacterAsync(request, token); return Created($"/api/v1/characters/{result.Id}", result);
    }
    [HttpPost("characters/restore-preset")] public Task<CharacterResponse> RestorePresetCharacter([FromBody] RestorePresetCharacterRequest? request, CancellationToken token) =>
        service.RestorePresetCharacterAsync(request, token);
    [HttpPut("characters/{id}")] public Task<CharacterResponse> UpdateCharacter(string id, SaveCharacterRequest request, CancellationToken token) => service.UpdateCharacterAsync(id, request, token);
    [HttpDelete("characters/{id}")] public async Task<IActionResult> DeleteCharacter(string id, CancellationToken token)
    {
        await service.DeleteCharacterAsync(id, token); return NoContent();
    }
    [HttpGet("characters/{id}/avatar")]
    public IActionResult Avatar(string id)
    {
        var path = service.GetAvatarPath(id);
        var contentType = Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp", _ => "image/jpeg" };
        return File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), contentType, enableRangeProcessing: true);
    }
    [HttpGet("preferences")] public ClientPreferencesResponse Preferences() => service.GetPreferences();
    [HttpPatch("preferences")] public Task<ClientPreferencesResponse> UpdatePreferences(UpdateClientPreferencesRequest request, CancellationToken token) => service.UpdatePreferencesAsync(request, token);
    [HttpGet("models")] public IReadOnlyList<ModelProfileResponse> Models() => service.GetModels();
    [HttpPost("models/scan")] public Task<ModelScanResponse> ScanModels(CancellationToken token) => service.ScanModelsAsync(token);
    [HttpPut("models/{id}/tags")] public Task<ModelProfileResponse> UpdateModelTags(string id,
        UpdateModelTagsRequest request, CancellationToken token) => service.UpdateModelTagsAsync(id, request, token);
    [HttpPut("models/selection")] public Task<IReadOnlyList<ModelProfileResponse>> SelectModels(UpdateModelSelectionRequest request, CancellationToken token) => service.UpdateModelSelectionAsync(request, token);
    [HttpPost("models/custom")] public async Task<ActionResult<ModelProfileResponse>> CreateCustomModel(SaveCustomModelRequest request, CancellationToken token)
    {
        var result = await service.CreateCustomModelAsync(request, token); return Created($"/api/v1/models/{result.Id}", result);
    }
    [HttpPut("models/custom/{id}")] public Task<ModelProfileResponse> UpdateCustomModel(string id, SaveCustomModelRequest request, CancellationToken token) => service.UpdateCustomModelAsync(id, request, token);
    [HttpDelete("models/custom/{id}")] public async Task<IActionResult> DeleteCustomModel(string id, CancellationToken token) { await service.DeleteCustomModelAsync(id, token); return NoContent(); }
    [HttpPost("models/network")] public async Task<ActionResult<ModelProfileResponse>> CreateNetworkModel(
        SaveNetworkModelRequest request, CancellationToken token)
    {
        var result = await service.CreateNetworkModelAsync(request, token);
        return Created($"/api/v1/models/{result.Id}", result);
    }
    [HttpPut("models/network/{id}")] public Task<ModelProfileResponse> UpdateNetworkModel(string id,
        SaveNetworkModelRequest request, CancellationToken token) => service.UpdateNetworkModelAsync(id, request, token);
    [HttpDelete("models/network/{id}")] public async Task<IActionResult> DeleteNetworkModel(string id,
        CancellationToken token) { await service.DeleteNetworkModelAsync(id, token); return NoContent(); }
    [HttpPut("appearance/media")] public Task<ClientPreferencesResponse> UpdateAppearance(UpdateAppearanceMediaRequest request, CancellationToken token) => service.UpdateAppearanceMediaAsync(request, token);
    [HttpPut("settings")] public Task<SaveSettingsResponse> SaveSettings(SaveSettingsRequest request, CancellationToken token) => service.SaveSettingsAsync(request, token);
    [HttpPut("user-profile")] public Task<ClientPreferencesResponse> SaveUserProfile(SaveUserProfileRequest request, CancellationToken token) => service.SaveUserProfileAsync(request, token);
    [HttpGet("appearance/{kind}")]
    public IActionResult Appearance(string kind)
    {
        var path = service.GetAppearancePath(kind);
        var contentType = Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp", _ => "image/jpeg" };
        return File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), contentType, enableRangeProcessing: true);
    }
}
