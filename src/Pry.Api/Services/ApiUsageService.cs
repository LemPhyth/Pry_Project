using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;

namespace Pry.Api.Services;

public sealed class ApiUsageService(MemoryDatabase database, BackendRuntime runtime,
    ModelCallTracker tracker, CompanionOperationCoordinator operations, TimeProvider clock)
{
    private void RequireRemote(string modelId)
    {
        var model = runtime.ModelProfiles.FirstOrDefault(x => x.Id == modelId) ?? throw new ResourceNotFoundException("model", modelId);
        if (model.Provider == "local-llama") throw new InteractionRejectedException("api_model_required", "此入口用于网络API模型。");
    }
    private static ApiCallPolicyResponse Response(ApiCallPolicy p) => new(p.ModelId, p.Revision, p.AllowBackgroundCalls, p.DailyBackgroundLimit);
    public async Task<ApiUsageResponse> GetAsync(string modelId, CancellationToken token)
    {
        RequireRemote(modelId);
        var start = new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
        var policy = await database.GetApiCallPolicyAsync(modelId, token);
        var usage = await database.GetApiUsageAsync(modelId, start, start.AddDays(1), token);
        return new(modelId, Response(policy), start, start.AddDays(1), usage.ForegroundCalls, usage.BackgroundCalls,
            Math.Max(0, policy.DailyBackgroundLimit - usage.BackgroundCalls), usage.DeliveredMessages,
            usage.KnownPromptTokens, usage.KnownCompletionTokens, usage.KnownTotalTokens, usage.UnknownUsageCalls,
            usage.RecentCalls.Select(x => new ApiCallResponse(x.Id, x.Purpose, x.StartedAtUtc, x.CompletedAtUtc,
                x.Outcome, x.UsageStatus, x.PromptTokens, x.CompletionTokens, x.TotalTokens, x.ErrorCode, x.Delivered)).ToArray());
    }
    public async Task<ApiCallPolicyResponse> SaveAsync(string modelId, SaveApiCallPolicyRequest request, CancellationToken token)
    {
        RequireRemote(modelId);
        if (request.ExpectedRevision < 0 || request.DailyBackgroundLimit is < 1 or > 1000)
            throw new ApiValidationException("dailyBackgroundLimit", "每日后台API尝试上限须为1至1000，版本号不能为负。");
        using var state = await operations.EnterStateAsync(token);
        var saved = await database.SaveApiCallPolicyAsync(modelId, request.ExpectedRevision, request.AllowBackgroundCalls,
            request.DailyBackgroundLimit, token) ?? throw new InteractionRejectedException("revision_conflict", "API许可已被修改，请重新读取后确认。");
        operations.Invalidate();
        await tracker.CancelBackgroundAsync(modelId);
        return Response(saved);
    }
}
