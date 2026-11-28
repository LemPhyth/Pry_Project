using Microsoft.AspNetCore.Mvc;
using Pry.Api.Services;
using Pry.Contracts;

namespace Pry.Api.Controllers;

[ApiController, Route("api/v1/models/{modelId}")]
public sealed class ApiUsageController(ApiUsageService service) : ControllerBase
{
    [HttpGet("api-usage")]
    public Task<ApiUsageResponse> Get(string modelId, CancellationToken token) => service.GetAsync(modelId, token);
    [HttpPut("api-call-policy")]
    public Task<ApiCallPolicyResponse> Save(string modelId, SaveApiCallPolicyRequest request, CancellationToken token) => service.SaveAsync(modelId, request, token);
}
