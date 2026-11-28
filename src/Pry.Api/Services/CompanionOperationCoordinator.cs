using System.Collections.Concurrent;

namespace Pry.Api.Services;

/// <summary>Serializes short state transitions, never holds a gate while generating model text.</summary>
public sealed class CompanionOperationCoordinator(TimeProvider clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _foregroundCount;
    private long _lastForeground = clock.GetTimestamp();
    private long _lastGlobalForeground = clock.GetTimestamp();
    private int _globalForegroundCount;
    private readonly ConcurrentDictionary<string, RoomActivity> _rooms = new(StringComparer.Ordinal);
    private CancellationTokenSource? _generation;
    private string? _generationRoom;

    public bool ForegroundBusy => Volatile.Read(ref _foregroundCount) > 0;
    public TimeSpan IdleFor => clock.GetElapsedTime(Interlocked.Read(ref _lastForeground));
    public bool ForegroundBusyFor(string room) => Volatile.Read(ref _globalForegroundCount) > 0 ||
        (_rooms.TryGetValue(room, out var state) && Volatile.Read(ref state.ForegroundCount) > 0);
    public TimeSpan IdleForRoom(string room)
    {
        var stamp = Interlocked.Read(ref _lastGlobalForeground);
        if (_rooms.TryGetValue(room, out var state)) stamp = Math.Max(stamp, Interlocked.Read(ref state.LastForeground));
        return clock.GetElapsedTime(stamp);
    }

    public async Task<IDisposable> EnterStateAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        return new Scope(() => _gate.Release());
    }

    public async Task<IDisposable> EnterForegroundAsync(CancellationToken token, string? conversationId = null)
    {
        using var state = await EnterStateAsync(token);
        Invalidate(conversationId);
        Interlocked.Increment(ref _foregroundCount);
        var room = conversationId is null ? null : _rooms.GetOrAdd(conversationId, _ => new(clock.GetTimestamp()));
        if (room is null) Interlocked.Increment(ref _globalForegroundCount);
        else Interlocked.Increment(ref room.ForegroundCount);
        return new Scope(() =>
        {
            Interlocked.Exchange(ref _lastForeground, clock.GetTimestamp());
            if (room is null)
            { Interlocked.Exchange(ref _lastGlobalForeground, clock.GetTimestamp()); Interlocked.Decrement(ref _globalForegroundCount); }
            else
            { Interlocked.Exchange(ref room.LastForeground, clock.GetTimestamp()); Interlocked.Decrement(ref room.ForegroundCount); }
            Interlocked.Decrement(ref _foregroundCount);
        });
    }

    // These three methods are called only inside EnterStateAsync's short critical section.
    public void Invalidate(string? conversationId = null)
    {
        Interlocked.Exchange(ref _lastForeground, clock.GetTimestamp());
        if (conversationId is null) Interlocked.Exchange(ref _lastGlobalForeground, clock.GetTimestamp());
        else Interlocked.Exchange(ref _rooms.GetOrAdd(conversationId, _ => new(clock.GetTimestamp())).LastForeground, clock.GetTimestamp());
        if (conversationId is null || _generationRoom is null || _generationRoom == conversationId) _generation?.Cancel();
    }

    public CancellationTokenSource BeginGeneration(CancellationToken token, string? conversationId = null)
    {
        if (_generation is not null) throw new InvalidOperationException("A proactive generation is already running.");
        _generationRoom = conversationId;
        return _generation = CancellationTokenSource.CreateLinkedTokenSource(token);
    }

    public void EndGeneration(CancellationTokenSource source)
    {
        if (ReferenceEquals(_generation, source)) { _generation = null; _generationRoom = null; }
        source.Dispose();
    }

    private sealed class Scope(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
    private sealed class RoomActivity(long stamp)
    {
        public int ForegroundCount;
        public long LastForeground = stamp;
    }
}
