namespace Pry.Core.Intelligence;

/// <summary>Response plan intent shared by ConversationRuntime, NarrativeHost and persistence records.</summary>
public enum ResponseIntent
{
    Acknowledge,
    ContinueTopic,
    Ask,
    Tease,
    PushBack,
    Comfort,
    Clarify,
    Refuse,
    Share,
    EndTopic,
    DoNothing,
    UseCapability
}
