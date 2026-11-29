using Pry.Contracts;

namespace Pry.App.Services;

/// <summary>
/// Lightweight in-process real-time synchronization bus shared by the main window,
/// the decoupled desktop pet host, and any future companion surfaces.
/// Eliminates multi-window SSE race/drift by broadcasting room messages, turn state,
/// active conversation changes, and read receipts instantaneously across all surfaces.
/// </summary>
public sealed class ConversationSyncBus
{
    public event Action<string, IReadOnlyList<ChatMessage>>? HistoryUpdated;
    public event Action<string, string?, bool>? TurnStateChanged;
    public event Action<string, CharacterSummaryResponse?>? ActiveConversationChanged;
    public event Action<string>? TurnSubmitted;
    public event Action<string>? TurnCancelled;
    public event Action<string>? ConversationRead;
    public event Action? RoomsChanged;
    public event Action? EventStreamReArmed;

    public string? ActiveConversationId { get; private set; }
    public CharacterSummaryResponse? ActiveCharacter { get; private set; }

    public void PublishHistory(string conversationId, IReadOnlyList<ChatMessage> messages)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        HistoryUpdated?.Invoke(conversationId, messages);
    }

    public void PublishTurnState(string conversationId, string? state, bool isBusy)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        TurnStateChanged?.Invoke(conversationId, state, isBusy);
    }

    public void PublishActiveConversation(string conversationId, CharacterSummaryResponse? character)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        ActiveConversationId = conversationId;
        if (character is not null) ActiveCharacter = character;
        ActiveConversationChanged?.Invoke(conversationId, character);
    }

    public void PublishTurnSubmitted(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        TurnSubmitted?.Invoke(conversationId);
    }

    public void PublishTurnCancelled(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        TurnCancelled?.Invoke(conversationId);
    }

    public void PublishConversationRead(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        ConversationRead?.Invoke(conversationId);
    }

    public void PublishRoomsChanged() => RoomsChanged?.Invoke();

    public void PublishEventStreamReArmed() => EventStreamReArmed?.Invoke();
}
