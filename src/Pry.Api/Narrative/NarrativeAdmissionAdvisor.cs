using Pry.Core.Intelligence;
using Pry.Core.Runtime;

namespace Pry.Api.Narrative;

// Runtime still checks cancellation, input versions and typing. Social choice belongs to Narrator.
public sealed class NarrativeAdmissionAdvisor : IReplyAdvisor
{
    public string Name => "narrator";
    public Task<ReplyAdvice> AdviseAsync(ReplyGateContext context, CancellationToken cancellationToken) =>
        Task.FromResult(new ReplyAdvice(true, ResponseIntent.ContinueTopic, "narrator_owns_communication"));
}
