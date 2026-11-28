namespace Pry.Core.Models;

/// <summary>Token counts reported by the provider for one actual request, not a local estimate.</summary>
public sealed record ChatUsageReport(long PromptTokens, long CompletionTokens, long TotalTokens);
