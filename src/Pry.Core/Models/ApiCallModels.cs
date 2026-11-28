namespace Pry.Core.Models;

public sealed record ApiCallPolicy(string ModelId, long Revision = 0, bool AllowBackgroundCalls = false,
    int DailyBackgroundLimit = 50);
public sealed record ApiCallIdentity(string CharacterId, string ConversationId, string Purpose,
    long TurnId, long GenerationId);
public sealed record ApiCallRecord(string Id, string ModelId, string Purpose, DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc, string Outcome, string UsageStatus, long? PromptTokens,
    long? CompletionTokens, long? TotalTokens, string? ErrorCode, bool Delivered);
public sealed record ApiUsageSnapshot(int ForegroundCalls, int BackgroundCalls, int DeliveredMessages,
    long KnownPromptTokens, long KnownCompletionTokens, long KnownTotalTokens, int UnknownUsageCalls,
    IReadOnlyList<ApiCallRecord> RecentCalls);
