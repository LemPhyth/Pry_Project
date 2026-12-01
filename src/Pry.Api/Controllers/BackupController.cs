using Microsoft.AspNetCore.Mvc;
using Pry.Api.Services;
using Pry.Contracts;

namespace Pry.Api.Controllers;

[ApiController]
[Route("api/v1/backup")]
public sealed class BackupController(BackupApplicationService service) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<BackupOverviewResponse>> GetOverview([FromQuery] string? directory, CancellationToken token) =>
        Ok(await service.GetOverviewAsync(directory, token));

    [HttpPost("create")]
    public async Task<ActionResult<BackupBundleSummary>> Create([FromBody] CreateBackupRequest? request, CancellationToken token)
    {
        var summary = await service.CreateAsync(request, token);
        return StatusCode(StatusCodes.Status201Created, summary);
    }

    [HttpPost("verify")]
    public async Task<ActionResult<VerifyBackupResponse>> Verify([FromBody] VerifyBackupRequest request, CancellationToken token) =>
        Ok(await service.VerifyAsync(request, token));

    [HttpPost("restore")]
    public async Task<ActionResult<RestoreBackupResponse>> Restore([FromBody] RestoreBackupRequest request, CancellationToken token) =>
        Ok(await service.RestoreAsync(request, token));

    [HttpGet("storage-location")]
    public ActionResult<DataStorageLocationResponse> GetStorageLocation() =>
        Ok(service.GetStorageLocation());

    [HttpPost("storage-location/migrate")]
    public async Task<ActionResult<MigrateStorageLocationResponse>> MigrateStorageLocation(
        [FromBody] MigrateStorageLocationRequest request, CancellationToken token) =>
        Ok(await service.MigrateStorageLocationAsync(request, token));
}
