using Pry.App.Services;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

public sealed class ApiUsagePresentationTests
{
    [Fact]
    public void Summary_uses_authoritative_attempts_remaining_and_unknown_count_instead_of_sent_messages()
    {
        var usage = new ApiUsageResponse("model", new("model", 2, true, 3), DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddDays(1), 5, 3, 0, 1, 12, 4, 16, 2, []);
        var text = ApiUsageText.Summary(usage);
        Assert.Contains("已用 3，剩余 0", text);
        Assert.Contains("前台调用 5", text);
        Assert.Contains("实际送达消息 1", text);
        Assert.Contains("总计 16", text);
        Assert.Contains("2 次用量未知", text);
        Assert.Contains("不是费用账单", text);
        Assert.Contains("全部角色和会话", ApiUsageText.Period(usage));
        Assert.Contains("UTC", ApiUsageText.Period(usage));
    }

    [Fact]
    public void Known_zero_unknown_and_missing_provider_fields_are_not_conflated()
    {
        var call = new ApiCallResponse("id", "foreground_chat", DateTimeOffset.UnixEpoch, null,
            "cancelled", "unknown", null, null, null, null, false);
        Assert.Contains("未知", ApiUsageText.Tokens(call));
        Assert.DoesNotContain("总计 0", ApiUsageText.Tokens(call));
        Assert.Contains("总计 0", ApiUsageText.Tokens(call with { UsageStatus = "provider", PromptTokens = 0, CompletionTokens = 0, TotalTokens = 0 }));
        Assert.Contains("总计 未提供", ApiUsageText.Tokens(call with { UsageStatus = "provider", PromptTokens = 2 }));
        Assert.Contains("未知", ApiUsageText.Tokens(call with { UsageStatus = "future_usage", TotalTokens = 100 }));
    }

    [Theory]
    [InlineData("foreground_chat", "前台对话")]
    [InlineData("background_followup", "后台续聊")]
    [InlineData("background_embedding", "后台记忆向量")]
    [InlineData("foreground_other", "其他模型调用")]
    public void Each_frozen_purpose_has_a_plain_language_label(string value, string expected) =>
        Assert.Contains(expected, ApiUsageText.Purpose(value));

    [Fact]
    public void A_fallback_call_does_not_claim_to_have_a_confirmed_foreground_origin()
    {
        Assert.Equal("其他模型调用（用途未细分）", ApiUsageText.Purpose("foreground_other"));
        Assert.DoesNotContain("前台", ApiUsageText.Purpose("foreground_other"));
    }

    [Fact]
    public void Provider_completion_and_legal_silence_do_not_invent_delivery()
    {
        var call = new ApiCallResponse("id", "background_followup", DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, "response_completed", "provider", 1, 1, 2, null, false);
        Assert.Contains("尚未确认送达", ApiUsageText.Call(call));
        Assert.DoesNotContain("已确认送达", ApiUsageText.Call(call));
        Assert.Contains("仍占调用", ApiUsageText.Call(call with { Outcome = "silent" }));
        Assert.Contains("已确认送达", ApiUsageText.Call(call with { Outcome = "delivered", Delivered = true }));
        Assert.Contains("1970-", ApiUsageText.Call(call));
    }
}
