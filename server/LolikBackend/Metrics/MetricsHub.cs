using System.Collections.Concurrent;
using System.Threading.Channels;
using LolikBackend.Contracts;

namespace LolikBackend.Metrics;

public sealed class MetricsHub
{
    private readonly ConcurrentDictionary<Guid, Channel<MetricSample>> _subscribers = new();
    private MetricSample? _latest;

    public MetricSample? Latest => _latest;

    public void Publish(MetricSample sample)
    {
        _latest = sample;
        foreach (var channel in _subscribers.Values)
            channel.Writer.TryWrite(sample);
    }

    public (Guid Id, ChannelReader<MetricSample> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<MetricSample>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _subscribers[id] = channel;
        if (_latest is { } latest) channel.Writer.TryWrite(latest);
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
    }
}
