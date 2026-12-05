using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using LolikBackend.Contracts;

namespace LolikBackend.Logging;

public sealed class LogEntry
{
    public string Ts { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string Level { get; set; } = "info";
    public string Source { get; set; } = "backend";
    public string Msg { get; set; } = "";
}

/// <summary>
/// In-memory log ring buffer plus fan-out for the /api/logs/stream SSE endpoint.
/// Every message is redacted before it enters the buffer or reaches subscribers.
/// </summary>
public sealed class LogHub
{
    private const int RingSize = 2000;
    private static readonly Regex KeyPattern = new(@"sk-lolik-[0-9a-fA-F]{8,}", RegexOptions.Compiled);
    private static readonly Regex BearerPattern = new(@"(?i)(bearer\s+)[A-Za-z0-9._\-]+", RegexOptions.Compiled);
    private static readonly Regex QuerySecretPattern = new(
        @"(?i)\b(api[_-]?key|access[_-]?token|token|secret|password)=([^&\s""']+)",
        RegexOptions.Compiled);

    private readonly object _lock = new();
    private readonly Queue<LogEntry> _ring = new();
    private readonly ConcurrentDictionary<Guid, Channel<LogEntry>> _subscribers = new();
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private bool _redact;

    public LogHub(IConfiguration config)
    {
        _redact = true;
        _ = config; // settings are applied later through SetRedaction
    }

    public void SetRedaction(bool enabled) => _redact = enabled;

    public IReadOnlyList<LogEntry> Snapshot(int max = 200)
    {
        lock (_lock)
        {
            return _ring.Reverse().Take(max).Reverse().ToList();
        }
    }

    public void Info(string source, string msg) => Publish(source, "info", msg);
    public void Warn(string source, string msg) => Publish(source, "warn", msg);
    public void Error(string source, string msg) => Publish(source, "error", msg);

    public void Publish(string source, string level, string msg)
    {
        if (string.IsNullOrEmpty(msg)) return;
        var entry = new LogEntry
        {
            Ts = DateTimeOffset.UtcNow.ToString("O"),
            Level = level,
            Source = source,
            Msg = Redact(msg),
        };

        lock (_lock)
        {
            _ring.Enqueue(entry);
            while (_ring.Count > RingSize) _ring.Dequeue();
        }

        foreach (var channel in _subscribers.Values)
        {
            channel.Writer.TryWrite(entry);
        }
    }

    public (Guid Id, ChannelReader<LogEntry> Reader) Subscribe(string? minimumLevel)
    {
        var rank = LevelRank(minimumLevel);
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _subscribers[id] = channel;

        // Seed with history so the UI is never empty.
        foreach (var entry in Snapshot(100))
        {
            if (LevelRank(entry.Level) >= rank) channel.Writer.TryWrite(entry);
        }

        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
    }

    public string Redact(string text)
    {
        if (!_redact) return text;
        var result = KeyPattern.Replace(text, "sk-lolik-***");
        result = BearerPattern.Replace(result, "$1***");
        result = QuerySecretPattern.Replace(result, "$1=***");
        return result;
    }

    public static int LevelRank(string? level) => level?.ToLowerInvariant() switch
    {
        "error" => 3,
        "warn" or "warning" => 2,
        _ => 1,
    };

    public string Serialize(LogEntry entry) => JsonSerializer.Serialize(entry, _json);
}
