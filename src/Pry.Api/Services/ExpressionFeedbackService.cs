using Pry.Contracts;
using Pry.Core.Memory;

namespace Pry.Api.Services;

/// <summary>
/// 显式表达反应的接收入口（Narrator v2 统一路径）：用户点击「就是这样／别这样说」后直接写入
/// SQLite 的 narrative_feedback 账本，由高级开关护门且仅归属于有效投递。
/// </summary>
public sealed class ExpressionFeedbackService(BackendRuntime runtime, MemoryDatabase database)
{
    public async Task<ExpressionFeedbackResponse> ReactAsync(string conversationId, long messageId,
        ExpressionFeedbackRequest request, CancellationToken token)
    {
        if (messageId <= 0) throw new ApiValidationException("messageId", "必须是一条已投递消息的编号");
        if (!runtime.Preferences.ExplicitExpressionFeedback)
            throw new ExpressionFeedbackRejectedException(ExpressionFeedbackErrorCodes.Disabled,
                "高级开关没有打开，这次点击不会被当作一次表态。");

        var result = await database.SetNarrativeFeedbackAsync(conversationId, messageId, request, token);
        if (result.Outcome == "conflict")
            throw new InteractionRejectedException("feedback_changed", "反馈状态已变化，请重新读取。");
        if (result.Outcome is "invalid" or "not_found" or "ineligible")
            throw new ExpressionFeedbackRejectedException(ExpressionFeedbackErrorCodes.NotAttributable,
                "无法将这次反馈归于有效投递，请重新读取状态。");
        return new(messageId, result.Reason == "suppressed"
            ? ExpressionFeedbackOutcomes.NothingToLearn
            : ExpressionFeedbackOutcomes.Recorded);
    }

    public Task<NarrativeFeedbackStateResponse> ReadAsync(string conversationId, long messageId, CancellationToken token) =>
        database.GetNarrativeFeedbackAsync(conversationId, messageId, token);

    public Task<NarrativeMutationResponse> RevokeAsync(string conversationId, long messageId,
        RevokeNarrativeFeedbackRequest request, CancellationToken token) =>
        database.RevokeNarrativeFeedbackAsync(conversationId, messageId, request, token);
}
