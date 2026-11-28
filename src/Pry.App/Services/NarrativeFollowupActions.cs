using Pry.Client;
using Pry.Contracts;

namespace Pry.App.Services;

public enum FollowupScheduleDisposition { Scheduled, AlreadySubmitting, NarratorRequired, ContactDisabled, WrongConversation }
public sealed record FollowupScheduleResult(FollowupScheduleDisposition Disposition, NarrativeIntentResponse? Intent = null);

/// <summary>UI-owned scheduling: a request gets one stable key and time window until its
/// result is known. It never enables contact, changes its target, or retries by itself.</summary>
public sealed class NarrativeFollowupActions(PryBackendClient api, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<(string Room, long Message, int Minutes), ScheduleNarrativeIntentRequest> _attempts = [];
    private readonly HashSet<(string Room, long Message, int Minutes)> _submitting = [];

    public async Task<FollowupScheduleResult> ScheduleAsync(string engine, string room, string character,
        long sourceMessageId, int minutes, CancellationToken token = default)
    {
        if (engine != "narrator") return new(FollowupScheduleDisposition.NarratorRequired);
        if (sourceMessageId <= 0 || minutes is not (1 or 10)) throw new ArgumentOutOfRangeException(nameof(minutes));
        var key = (room, sourceMessageId, minutes);
        if (!_submitting.Add(key)) return new(FollowupScheduleDisposition.AlreadySubmitting);
        try
        {
            var policy = await api.GetProactivePolicyAsync(character, token);
            if (!policy.Enabled) return new(FollowupScheduleDisposition.ContactDisabled);
            if (policy.ConversationId != room) return new(FollowupScheduleDisposition.WrongConversation);
            if (!_attempts.TryGetValue(key, out var request))
            {
                var due = _clock.GetUtcNow().AddMinutes(minutes);
                request = new(sourceMessageId, Guid.NewGuid().ToString("N"), due, due.AddHours(24));
                _attempts[key] = request;
            }
            // On an uncertain receipt, manual retry uses the exact same key and dates.
            // The API owns replay and the authoritative source/permission checks.
            var result = await api.ScheduleNarrativeIntentAsync(room, request, token);
            if (result.ConversationId != room || result.SourceMessageId != sourceMessageId ||
                result.DueAtUtc != request.DueAtUtc || result.ExpiresAtUtc != request.ExpiresAtUtc)
                throw new InvalidDataException("续聊登记回执与请求不一致，结果尚未确认。");
            _attempts.Remove(key);
            return new(FollowupScheduleDisposition.Scheduled, result);
        }
        catch (PryBackendException error) when ((int)error.StatusCode is >= 400 and < 500)
        {
            _attempts.Remove(key); // an explicit rejection did not register this request
            throw;
        }
        finally { _submitting.Remove(key); }
    }
}

public static class NarrativeFollowupText
{
    public static string Source(NarrativeIntentResponse intent) => intent.SourceKind switch
    {
        "scene" => "场景推进" + Commit(intent),
        "narrative_commit" => "叙事意图（角色近况）" + Commit(intent),
        "user_message" when intent.SourceMessageId is > 0 => $"来源用户消息 #{intent.SourceMessageId}",
        _ => "来源未说明"
    };
    private static string Commit(NarrativeIntentResponse intent) =>
        string.IsNullOrWhiteSpace(intent.SourceCommitId) ? "" : $" · 提交 {intent.SourceCommitId}";
    public static string Confirmation(NarrativeIntentResponse intent) => intent.State == "pending"
        ? $"续聊登记已确认 · {intent.DueAtUtc.LocalDateTime:HH:mm} 起评估，不保证发送"
        : IsPending(intent) ? $"续聊登记已确认 · {State(intent)}，不保证发送"
        : $"这条续聊计划已结束 · {State(intent)}";
    public static bool IsPending(NarrativeIntentResponse intent) => intent.State is "pending" or "evaluating" or "prepared";
    public static string Blocked(FollowupScheduleDisposition result) => result switch
    {
        FollowupScheduleDisposition.NarratorRequired => "稍后续聊只在新叙事实验中可用。",
        FollowupScheduleDisposition.ContactDisabled => "请先在主动话题设置中，明确开启当前角色对本房间的主动联系，再登记续聊。",
        FollowupScheduleDisposition.WrongConversation => "主动联系目前指向其他房间，请先在主动话题设置中选择本房间。",
        FollowupScheduleDisposition.AlreadySubmitting => "正在确认这条续聊登记，请稍候。",
        _ => "续聊登记尚未确认。"
    };
    public static string State(NarrativeIntentResponse intent) => intent.State switch
    {
        "pending" => Reason(intent.Reason), "evaluating" => "正在评估是否续聊", "prepared" => "正在等待送达许可",
        "sent" => "已发送", "silent" => "本次评估选择不联系", "cancelled" => "已取消", "expired" => "已过期",
        "advanced" => "近况已更新，未发送消息",
        "timed_out" => "评估超时", "failed" => "评估失败", _ => "等待状态更新"
    };
    public static string Reason(string? reason) => reason switch
    {
        "disabled" => "等待开启主动联系", "model_not_loaded" => "等待聊天模型加载", "quiet_hours" => "等待安静时段结束",
        "user_busy" => "等待你空闲", "activity_stale" => "等待应用同步活动状态", "target_unavailable" => "等待本房间可联系",
        "minimum_interval" => "等待联系间隔", "daily_limit" => "等待每日限额恢复", "idle_threshold" => "等待空闲时长",
        "api_background_disabled" => "后台 API 调用未获许可，可到主动话题设置检查",
        "api_background_limit" => "本模型今日后台 API 次数已用完",
        "api_call_permission_changed" => "后台 API 许可已变化，旧评估不再具有资格",
        "life_disabled" or "narrator_life_disabled" => "持续生活已关闭",
        "not_initialized" or "no_motive" or "awaiting_due" or "policy_changed" or "scene_due" or "restored_snapshot"
            => NarrativeContinuityText.Reason(reason),
        "world_updated" or "narrator_world_updated" => "近况已更新，未发送消息",
        "awaiting_user_reply" => "等待你回复后再联系", _ => "等待到期评估"
    };
}
