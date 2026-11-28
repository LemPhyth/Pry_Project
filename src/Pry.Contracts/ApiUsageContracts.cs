namespace Pry.Contracts;

public sealed record SaveApiCallPolicyRequest(long ExpectedRevision, bool AllowBackgroundCalls = false,
    int DailyBackgroundLimit = 3);
public sealed record ApiCallPolicyResponse(string ModelId, long Revision, bool AllowBackgroundCalls,
    int DailyBackgroundLimit);
public sealed record ApiCallResponse(string Id, string Purpose, DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc, string Outcome, string UsageStatus, long? PromptTokens,
    long? CompletionTokens, long? TotalTokens, string? ErrorCode, bool Delivered);
public sealed record ApiUsageResponse(string ModelId, ApiCallPolicyResponse Policy,
    DateTimeOffset PeriodStartUtc, DateTimeOffset ResetsAtUtc, int ForegroundCalls, int BackgroundCalls,
    int BackgroundRemaining, int DeliveredMessages, long KnownPromptTokens, long KnownCompletionTokens,
    long KnownTotalTokens, int UnknownUsageCalls, IReadOnlyList<ApiCallResponse> RecentCalls);
