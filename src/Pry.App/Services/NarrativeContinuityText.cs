using Pry.Contracts;

namespace Pry.App.Services;

public static class NarrativeContinuityText
{
    public static string Kind(string? value) => value switch
    {
        "UserReportedFact" => "用户陈述的事实", "CharacterFiction" => "角色虚构经历",
        "CharacterBelief" => "角色信念", "Proposal" => "尚未确认的提议",
        "ConfirmedAgreement" => "显式确认的约定", "NarrativeProse" => "叙事记录", _ => "未识别的资料类型"
    };
    public static string Origin(string? value) => value switch
    {
        "UserMessageEvidence" => "用户消息依据", "HostObservation" => "应用观察",
        "ExplicitFeedback" => "显式反馈", "NarrativeProse" => "叙事记录",
        "ModelSelfReport" => "模型自述", "Intent" => "后续意图",
        "manual" => "人工录入或确认保留", "extraction" => "从用户消息提取",
        "correction" => "用户更正", "legacy" => "继承的旧资料", _ => "来源未说明"
    };
    public static string Source(NarrativeSourceResponse source) =>
        (source.Kind switch { "user_message" => "用户消息", "narrative_commit" => "叙事提交",
            "explicit_feedback" => "显式反馈", "author_edit" => "作者编辑", "legacy_state" => "继承状态", _ => "其他来源" }) +
        $" · {source.Id} · 版本 {source.Revision}" + (source.MessageId is { } message ? $" · 消息 #{message}" : "") +
        (source.Valid ? " · 依据有效" : " · 依据已失效");
    public static string Domain(string? domain) => domain?.ToLowerInvariant() switch
    { "scene" => "场景", "mood" => "心情", "motive" => "当前动机", "relationship" => "关系描述", _ => "其他变化" };
    public static string Status(string? status) => status switch
    {
        "active" or "applied" => "有效", "superseded" => "已被后续变化替代", "reverted" => "已撤销",
        "orphaned" => "依据已删除", "forgotten" => "已遗忘", "confirmed" => "已确认",
        "rejected" => "未形成可复用的表达经验", "deduplicated" => "已有相同表达经验",
        "suppressed" => "表达经验已停用", "revoked" => "反馈已撤回", "source_invalidated" => "依据已失效",
        "superseded_canon" => "作者设定已更新，这项变化已停用",
        "invalidated" => "已失效", "pending" => "待处理", _ => "状态未说明"
    };
    public static string Mutation(NarrativeMutationResponse result) => result.Outcome switch
    {
        "applied" => "修改已保存", "reverted" => "变化已撤销", "revoked" => "反馈已撤回",
        "forgotten" => "资料已遗忘", "confirmed" => "约定已显式确认", "unchanged" => "本次没有产生新变更",
        _ => "服务返回了未识别的结果，请重新读取核对"
    };
    public static string Feedback(string? state) => state switch
    { "none" => "尚未反馈", "approved" => "已认可表达", "rejected" => "已反对表达", "revoked" => "反馈已撤回", "suppressed" => "反馈已失效", _ => "反馈状态未知" };
    public static string Reason(string? reason) => reason switch
    {
        "world_updated" or "narrator_world_updated" => "近况已更新，未发送消息",
        "disabled" or "life_disabled" or "narrator_life_disabled" => "持续生活已关闭", "model_not_loaded" => "等待聊天模型加载，不会自动加载模型",
        "not_initialized" => "尚无叙事近况，可先交流或手工设置",
        "no_motive" => "当前没有待推进的动机", "awaiting_due" => "等待下次评估时间",
        "policy_changed" => "设置已更新，请按当前许可核对", "scene_due" => "场景已到评估时间，等待调度",
        "restored_snapshot" => "已从备份恢复，后台生活已关闭，旧计划不会自动重放",
        "delivery_or_source_ineligible" => "这条消息的投递或来源暂不具备反馈资格",
        "api_background_disabled" => "后台 API 调用未获许可", "api_background_limit" => "本模型今日后台 API 次数已达上限",
        "api_call_permission_changed" => "后台许可已变化，旧结果不再有效", "quiet_hours" => "当前处于安静时段",
        "user_busy" => "等待你空闲", "generating" or "evaluating" => "正在评估近况", "scheduled" or "not_due" => "等待下次评估",
        "source_unavailable" or "source_invalidated" => "依据不可用，不能继续沿用", "message_not_delivered" => "消息尚未真实送达",
        "not_attributable" => "这条消息没有可归属的表达依据", "user_message" => "用户消息不接受表达反馈",
        _ => "请按服务返回的当前状态核对（" + (string.IsNullOrWhiteSpace(reason) ? "未说明原因" : reason) + "）"
    };
}
