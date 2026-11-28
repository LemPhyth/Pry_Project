using Pry.Client;
using Pry.Contracts;

namespace Pry.App.Services;

public enum NarrativeFeedbackAction { Approve, Reject, Revoke }
public sealed record NarrativeFeedbackResult(NarrativeFeedbackStateResponse? State, string Status, Exception? Error = null);

/// <summary>An uncertain mutation is read back, never automatically resent. A deliberate
/// retry reuses the original key and CAS version until a newer state is observed.</summary>
public sealed class NarrativeFeedbackActions(PryBackendClient api)
{
    private sealed record Attempt(NarrativeFeedbackAction Action, long Revision, string Key);
    private readonly Dictionary<(string, long), Attempt> _attempts = [];
    private readonly HashSet<(string, long)> _busy = [];
    public async Task<NarrativeFeedbackStateResponse> ReadAsync(string room, long message, CancellationToken token = default)
    {
        var state = await api.GetNarrativeFeedbackAsync(room, message, token);
        if (state.MessageId != message) throw new InvalidDataException("反馈回执的消息编号不一致。");
        return state;
    }
    public async Task<NarrativeFeedbackResult> ApplyAsync(string room, long message, NarrativeFeedbackAction action,
        bool allowNewFeedback, CancellationToken token = default)
    {
        var target = (room, message);
        if (!_busy.Add(target)) return new(null, "正在核对这条反馈，请稍候。");
        try
        {
            var state = await ReadAsync(room, message, token); // mandatory read before every explicit retry
            if (state.State is not ("none" or "approved" or "rejected" or "revoked" or "suppressed"))
                return new(state, "反馈状态尚未识别，只能重新读取，未提交新反馈。");
            if (_attempts.TryGetValue(target, out var previous))
            {
                if (state.Revision > previous.Revision)
                {
                    _attempts.Remove(target);
                    if (previous.Action == action && Matches(state, action)) return new(state, "已从当前状态确认这条反馈，不再重复提交。");
                }
                else if (previous.Action != action)
                    return new(state, "上一次操作结果仍未确认，请先核对状态，暂不提交相反操作。");
            }
            if (Matches(state, action)) return new(state, "当前已经是此反馈状态，没有重复提交。");
            if (action == NarrativeFeedbackAction.Revoke)
            {
                if (state.State is not ("approved" or "rejected")) return new(state, "当前没有可撤回的反馈。");
            }
            else if (!allowNewFeedback || !state.Eligible)
                return new(state, !allowNewFeedback ? "新表达反馈开关未开启；仍可查看和撤回已有反馈。" : NarrativeContinuityText.Reason(state.Reason));
            if (!_attempts.TryGetValue(target, out var attempt))
                _attempts[target] = attempt = new(action, state.Revision, Guid.NewGuid().ToString("N"));
            try
            {
                if (action == NarrativeFeedbackAction.Revoke)
                    await api.RevokeNarrativeFeedbackAsync(room, message, new(attempt.Revision, attempt.Key), token);
                else await api.SendNarrativeFeedbackAsync(room, message,
                    new(action == NarrativeFeedbackAction.Approve, attempt.Key, attempt.Revision), token);
            }
            catch (Exception ex)
            {
                // A failed receipt may have committed. Reconcile once without a second mutation.
                try
                {
                    var observed = await ReadAsync(room, message, token);
                    if (observed.Revision > attempt.Revision && Matches(observed, action))
                    { _attempts.Remove(target); return new(observed, "回执中断后已从当前状态确认操作结果。"); }
                    return new(observed, "操作结果尚未确认，已读取当前状态；不会自动重发。再次操作前请核对。", ex);
                }
                catch { return new(null, "操作与状态读取均未确认；不会自动重发，请稍后读取状态。", ex); }
            }
            var current = await ReadAsync(room, message, token);
            if (current.Revision > attempt.Revision) _attempts.Remove(target);
            return new(current, Matches(current, action) ? "已读取并确认当前反馈状态。" : "请求已有回执，但当前状态未确认此变更，请核对；不会自动重试。");
        }
        catch (Exception ex) { return new(null, "未能确认反馈状态；没有自动重发操作，请重新读取核对。", ex); }
        finally { _busy.Remove(target); }
    }
    private static bool Matches(NarrativeFeedbackStateResponse state, NarrativeFeedbackAction action) => state.State ==
        (action switch { NarrativeFeedbackAction.Approve => "approved", NarrativeFeedbackAction.Reject => "rejected", _ => "revoked" });
}
