namespace LolikBackend.Proxy;

public sealed class QueueTicket
{
    internal QueueTicket() { }
}

public sealed record QueueStats(int Active, int Waiting, int Limit);

/// <summary>
/// Single-generation gate. One caller holds the slot; up to MaxWaiting others queue.
/// The 9th waiter is rejected so a flood cannot grow memory without bound.
/// </summary>
public sealed class GenerationQueue
{
    public const int MaxWaiting = 8;
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly object _lock = new();
    private int _waiting;
    private int _active;

    public QueueStats Stats
    {
        get { lock (_lock) return new QueueStats(_active, _waiting, 1); }
    }

    /// <summary>Reserve a queue position. Returns null when the queue is already full.</summary>
    public QueueTicket? Enqueue()
    {
        lock (_lock)
        {
            if (_waiting >= MaxWaiting) return null;
            _waiting++;
            return new QueueTicket();
        }
    }

    /// <summary>Wait for the slot. The returned lease must be disposed to release it.</summary>
    public async Task<IDisposable> AcquireAsync(QueueTicket ticket, CancellationToken ct)
    {
        try
        {
            await _slot.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            lock (_lock) _waiting = Math.Max(0, _waiting - 1);
            throw;
        }

        lock (_lock)
        {
            _waiting = Math.Max(0, _waiting - 1);
            _active++;
        }
        return new SlotLease(this);
    }

    private void Release()
    {
        lock (_lock) _active = Math.Max(0, _active - 1);
        _slot.Release();
    }

    private sealed class SlotLease : IDisposable
    {
        private GenerationQueue? _owner;
        public SlotLease(GenerationQueue owner) => _owner = owner;
        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Release();
        }
    }
}
