using Pry.Contracts;

namespace Pry.App.Services;

/// <summary>Only presents server counters. It never infers usage from delivered messages.</summary>
public static class ApiUsageText
{
    public static string Period(ApiUsageResponse usage) =>
        $"本模型全部角色和会话共享额度，按 UTC 自然日统计。\n本地时间 {usage.PeriodStartUtc.ToLocalTime():yyyy-MM-dd HH:mm} 至 {usage.ResetsAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} 重置。";

    public static string Summary(ApiUsageResponse usage) =>
        $"今日后台 API 尝试：上限 {usage.Policy.DailyBackgroundLimit}，已用 {usage.BackgroundCalls}，剩余 {usage.BackgroundRemaining}。\n" +
        $"前台调用 {usage.ForegroundCalls} 次；实际送达消息 {usage.DeliveredMessages} 条。尝试次数不等于送达次数。\n" +
        $"Provider 已报 token 合计：输入 {usage.KnownPromptTokens}，输出 {usage.KnownCompletionTokens}，总计 {usage.KnownTotalTokens}。" +
        (usage.UnknownUsageCalls > 0 ? $"另有 {usage.UnknownUsageCalls} 次用量未知，已报合计不代表全部消耗。" : "本日没有用量未知的调用。") +
        "\n这里只显示调用数与 Provider 已报用量，不是费用账单；取消或断流可能已经产生消耗。";

    public static string Purpose(string? purpose) => purpose switch
    {
        "foreground_chat" => "前台对话", "background_followup" => "后台续聊评估",
        "background_intent" => "后台到期意图评估", "background_scene" => "后台独立生活近况评估",
        "background_embedding" => "后台记忆向量（索引／查询）", "foreground_other" => "其他模型调用（用途未细分）",
        _ => "其他用途（服务未说明）"
    };

    public static string Outcome(string? outcome) => outcome switch
    {
        "started" => "请求已开始，结果未定", "response_completed" => "Provider 响应完毕，尚未确认送达",
        "failed" => "调用失败", "cancelled" => "已取消", "interrupted" => "响应中断",
        "rejected" => "宿主校验拒绝", "silent" => "合法沉默（仍占调用）",
        "world_updated" or "narrator_world_updated" => "近况已更新，未发送消息",
        "accepted" => "校验通过，等待投递", "delivered" => "调用结束",
        _ => "结果未说明"
    };

    public static string Tokens(ApiCallResponse call) => call.UsageStatus == "provider"
        ? $"Provider 实报 token：输入 {Token(call.PromptTokens)}，输出 {Token(call.CompletionTokens)}，总计 {Token(call.TotalTokens)}"
        : "token 用量未知（可能已经产生消耗）";

    public static string Call(ApiCallResponse call) =>
        $"{call.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Purpose(call.Purpose)} · {Outcome(call.Outcome)}\n" +
        $"{(call.Delivered ? "已确认送达" : "未确认送达")} · {Tokens(call)}" +
        (string.IsNullOrWhiteSpace(call.ErrorCode) ? "" : $"\n错误编号：{call.ErrorCode}");

    private static string Token(long? value) => value is >= 0 ? value.Value.ToString() : "未提供";
}
