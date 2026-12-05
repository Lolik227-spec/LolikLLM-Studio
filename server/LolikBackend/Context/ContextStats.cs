using System.Text.Json.Serialization;

namespace LolikBackend.Context;

/// <summary>One measured context snapshot from the local llama backend.</summary>
public sealed record ContextStats(
    [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
    [property: JsonPropertyName("prefill_tps")] double PrefillTps,
    [property: JsonPropertyName("decode_tps")] double DecodeTps,
    [property: JsonPropertyName("cache_n")] int CacheN,
    [property: JsonPropertyName("cached_tokens")] int CachedTokens,
    [property: JsonPropertyName("context_size")] int ContextSize,
    [property: JsonPropertyName("active_mode")] string ActiveMode,
    [property: JsonPropertyName("updated_at")] DateTime UpdatedAt);

/// <summary>
/// Thread-safe ring buffer of the most recent context snapshots. Kept deliberately small
/// (50 entries) because the studio polls the aggregate, not the whole history.
/// </summary>
public sealed class ContextStatsTracker
{
    public const int Capacity = 50;

    private readonly ContextStats?[] _ring = new ContextStats?[Capacity];
    private readonly object _gate = new();
    private int _next;
    private int _count;

    public void Record(ContextStats stats)
    {
        if (stats is null) throw new ArgumentNullException(nameof(stats));
        lock (_gate)
        {
            _ring[_next] = stats;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity) _count++;
        }
    }

    public ContextStats? Latest()
    {
        lock (_gate)
        {
            if (_count == 0) return null;
            var index = (_next - 1 + Capacity) % Capacity;
            return _ring[index];
        }
    }

    /// <summary>Oldest to newest.</summary>
    public IReadOnlyList<ContextStats> Snapshot()
    {
        lock (_gate)
        {
            var result = new List<ContextStats>(_count);
            var start = (_next - _count + Capacity) % Capacity;
            for (var i = 0; i < _count; i++)
            {
                var value = _ring[(start + i) % Capacity];
                if (value != null) result.Add(value);
            }
            return result;
        }
    }

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_ring);
            _next = 0;
            _count = 0;
        }
    }
}
