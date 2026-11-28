namespace Pry.App.Services;

/// <summary>
/// Composer ownership shared by the window and regression tests. Role generation is
/// separate from a pending submission receipt; Stop is ordered after that receipt.
/// All calls are owned by the UI thread. This class performs no HTTP or UI work itself.
/// </summary>
public sealed class MessengerComposerState(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private DateTimeOffset? _lastEdit;
    private TaskCompletionSource? _receipt;
    private string? _submissionRoom;
    private readonly SemaphoreSlim _activityGate = new(1, 1);
    private bool _activityPending;

    public bool ReplyBusy { get; private set; }
    public bool IsSubmitting { get; private set; }
    public bool IsStopping { get; private set; }
    public bool CanSubmit => !IsSubmitting && !IsStopping;
    public long DraftRevision { get; private set; }
    public bool IsTyping => _lastEdit is { } edited && _clock.GetUtcNow() - edited < TimeSpan.FromSeconds(3);
    public Action? Changed { get; set; }

    public void SetReplyBusy(bool value) { ReplyBusy = value; Changed?.Invoke(); }
    public void DraftChanged(bool userEdit)
    {
        DraftRevision++;
        if (userEdit) _lastEdit = _clock.GetUtcNow();
    }
    public void StopTyping() => _lastEdit = null;
    public bool IsCurrentDraft(long revision) => revision == DraftRevision;

    public async Task ReportActivityAsync(Func<Task> report, bool waitForPrevious = false)
    {
        _activityPending = true;
        if (waitForPrevious) await _activityGate.WaitAsync();
        else if (!await _activityGate.WaitAsync(0)) return;
        try
        {
            do
            {
                _activityPending = false;
                await report();
            } while (_activityPending);
        }
        finally { _activityGate.Release(); }
    }

    public async Task RemoveActivityAsync(Func<Task> remove)
    {
        await _activityGate.WaitAsync();
        try { await remove(); }
        finally { _activityGate.Release(); }
    }

    public async Task<bool> SubmitAsync(string room, Func<Task> reportActivity, Func<Task> submit)
    {
        if (!CanSubmit) return false;
        var receipt = new TaskCompletionSource();
        _receipt = receipt;
        _submissionRoom = room;
        IsSubmitting = true;
        ReplyBusy = true;
        StopTyping();
        Changed?.Invoke();
        try
        {
            // reportActivity waits for the preceding typing request to finish before
            // publishing the current state. Its old true must not arrive after submit.
            await reportActivity();
            await submit();
            return true;
        }
        finally
        {
            IsSubmitting = false;
            _receipt = null;
            _submissionRoom = null;
            Changed?.Invoke();
            receipt.TrySetResult();
        }
    }

    public async Task<bool> StopAsync(string room, Func<Task> cancel)
    {
        if (IsStopping) return false;
        var pending = _submissionRoom == room ? _receipt?.Task : null;
        IsStopping = true;
        Changed?.Invoke();
        try
        {
            // A cancel sent before POST acceptance cannot stop that future turn.
            if (pending is not null) await pending;
            await cancel();
            return true;
        }
        finally
        {
            IsStopping = false;
            Changed?.Invoke();
        }
    }
}
