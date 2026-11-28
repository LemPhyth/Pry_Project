using Microsoft.AspNetCore.Mvc;
using Pry.Api.Narrative;
using Pry.Contracts;

namespace Pry.Api.Controllers;

[ApiController,Route("api/v1/conversations/{conversationId}/narrative-intents")]
public sealed class NarrativeIntentsController(NarrativeIntentService service):ControllerBase
{
    [HttpGet] public Task<IReadOnlyList<NarrativeIntentResponse>> List(string conversationId,CancellationToken token)
        =>service.ListAsync(conversationId,token);
    [HttpPost] public Task<NarrativeIntentResponse> Schedule(string conversationId,ScheduleNarrativeIntentRequest request,CancellationToken token)
        =>service.ScheduleAsync(conversationId,request,token);
    [HttpDelete("{intentId}")] public async Task<IActionResult> Cancel(string conversationId,string intentId,CancellationToken token)
    {await service.CancelAsync(conversationId,intentId,token);return NoContent();}
}
