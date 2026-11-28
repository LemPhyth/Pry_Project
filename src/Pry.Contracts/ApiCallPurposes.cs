namespace Pry.Contracts;

/// <summary>Closed call-purpose vocabulary shared by admission, cancellation, commit gates and reporting.</summary>
public static class ApiCallPurposes
{
    public const string ForegroundChat = "foreground_chat";
    public const string ForegroundOther = "foreground_other";
    public const string BackgroundFollowup = "background_followup";
    public const string BackgroundEmbedding = "background_embedding";
    public const string BackgroundIntent = "background_intent";
    public const string BackgroundScene = "background_scene";

    public static bool IsKnown(string? value) => value is ForegroundChat or ForegroundOther
        or BackgroundFollowup or BackgroundEmbedding or BackgroundIntent or BackgroundScene;

    public static bool IsBackground(string? value) => value is BackgroundFollowup or BackgroundEmbedding
        or BackgroundIntent or BackgroundScene;
}
