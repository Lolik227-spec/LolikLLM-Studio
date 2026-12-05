namespace LolikBackend.Metrics;

/// <summary>
/// One generation's real numbers, extracted from the upstream llama-server response. All fields
/// are nullable because streaming responses only include <c>timings</c>/<c>usage</c> in the final
/// chunk and some clients omit <c>stream_options.include_usage</c>.
/// </summary>
public sealed record RuntimeSample(
    double? PromptPerSecond,
    double? PredictedPerSecond,
    long? CacheN,
    long? PromptN,
    long? PredictedN,
    long? UsagePromptTokens,
    long? CompletionTokens,
    long? CachedTokens,
    long? ReusedTokens,
    long? ContextTokens,
    double? TtftMs,
    string Pipeline,
    DateTimeOffset At)
{
    /// <summary>True when the newest response carried no timings/usage (previous values kept).</summary>
    public bool Stale { get; init; }
}

/// <summary>
/// Rolling runtime statistics for the GUI strip. Fed exclusively from the proxy path, so it
/// reports what the engine actually returned rather than a client-side estimate. Holds the last
/// 50 requests in memory; nothing is persisted.
/// </summary>
public sealed class RuntimeStats
{
    public const int MaxHistory = 50;

    private readonly object _lock = new();
    private readonly Queue<RuntimeSample> _history = new();
    private RuntimeSample? _last;

    public RuntimeSample? Last
    {
        get { lock (_lock) return _last; }
    }

    public IReadOnlyList<RuntimeSample> History
    {
        get { lock (_lock) return _history.ToArray(); }
    }

    public void Record(RuntimeSample sample)
    {
        lock (_lock)
        {
            _last = sample with { Stale = false };
            _history.Enqueue(_last);
            while (_history.Count > MaxHistory) _history.Dequeue();
        }
    }

    /// <summary>
    /// A streaming response finished without a usage/timings chunk. Keep the previous numbers so
    /// the GUI can still show them, but mark them stale instead of pretending they are current.
    /// </summary>
    public void MarkStale()
    {
        lock (_lock)
        {
            if (_last is not null) _last = _last with { Stale = true };
        }
    }
}
