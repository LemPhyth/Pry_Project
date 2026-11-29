using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App.DesktopPet;

/// <summary>
/// Standalone decoupled Desktop Pet host managing the pet provider registry, custom pet packs,
/// pet window lifecycle, preferences synchronization, and shared <see cref="ConversationSyncBus"/> bridge.
/// Keeps the main application shell cleanly isolated from pet internals so new built-in or user custom pets
/// can be registered and hot-swapped without modifying the main window.
/// </summary>
public sealed class DesktopPetHostService : IDisposable
{
    private readonly PryBackendClient _api;
    private readonly ConversationSyncBus _syncBus;
    private readonly DesktopPetRegistry _registry;
    private DesktopPetWindow? _window;
    private DesktopPetPreferences _preferences = new();
    private bool _disposed;

    public DesktopPetHostService(
        PryBackendClient api,
        ConversationSyncBus syncBus,
        DesktopPetRegistry? registry = null)
    {
        _api = api;
        _syncBus = syncBus;
        _registry = registry ?? new DesktopPetRegistry();

        _syncBus.ActiveConversationChanged += OnActiveConversationChanged;
        _syncBus.EventStreamReArmed += OnEventStreamReArmed;
    }

    public DesktopPetRegistry Registry => _registry;
    public DesktopPetPreferences Preferences => _preferences;
    public bool IsVisible => _preferences.Enabled && _window?.IsVisible == true;
    public bool IsClickThroughLocked => _window?.IsClickThroughLocked == true;

    public event Action? OpenMainWindowRequested;
    public event Action? StateChanged;

    public void ApplyPreferences(DesktopPetPreferences preferences)
    {
        if (_disposed) return;
        _preferences = preferences;
        if (preferences.Enabled)
        {
            EnsureWindow();
            _window!.ApplyPreferences(preferences);
            _window.ShowPet();
        }
        else
        {
            _window?.ApplyPreferences(preferences);
            _window?.HidePet();
        }
        StateChanged?.Invoke();
    }

    public async Task ToggleEnabledAsync()
    {
        await PersistEnabledAsync(!_preferences.Enabled);
    }

    public async Task PersistEnabledAsync(bool enabled)
    {
        var updated = _preferences with { Enabled = enabled };
        ApplyPreferences(updated);
        try
        {
            await _api.UpdatePreferencesAsync(new UpdateClientPreferencesRequest(
                null, null, null, updated, null, null, null, null));
        }
        catch { }
    }

    public void SetClickThroughLocked(bool locked)
    {
        _window?.SetClickThroughLocked(locked);
        StateChanged?.Invoke();
    }

    public void ReloadCustomPacks()
    {
        _registry.ReloadCustomPacks();
        _window?.RefreshActivePetProvider();
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _syncBus.ActiveConversationChanged -= OnActiveConversationChanged;
        _syncBus.EventStreamReArmed -= OnEventStreamReArmed;
        _window?.DisposePet();
        _window = null;
    }

    private void EnsureWindow()
    {
        if (_window is not null || _disposed) return;
        var window = _window = new DesktopPetWindow(_api, _registry, _syncBus);
        window.OpenMainWindowRequested += () => OpenMainWindowRequested?.Invoke();
        window.PreferencesUpdatedByPet += updated =>
        {
            _preferences = updated;
            StateChanged?.Invoke();
        };
        window.HiddenByUser += () => _ = PersistEnabledAsync(false);
        window.ClickThroughLockChanged += _ => StateChanged?.Invoke();

        if (_syncBus.ActiveConversationId is { Length: > 0 } roomId)
            window.SetActiveConversation(roomId, _syncBus.ActiveCharacter);
    }

    private void OnActiveConversationChanged(string roomId, CharacterSummaryResponse? character) =>
        _window?.SetActiveConversation(roomId, character);

    private void OnEventStreamReArmed() =>
        _window?.ReArmEventStream();
}
