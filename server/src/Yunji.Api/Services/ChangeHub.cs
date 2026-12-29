using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Yunji.Api.Services;

public sealed record ChangeEvent(
    string OrgId, long Rev, string ItemId, bool Deleted, string DeviceId,
    string Kind = "change", string? CommentId = null);

/// <summary>
/// 进程内 org 变更广播。单实例部署足够；水平扩展时替换为 Redis/NATS 实现。
/// </summary>
public sealed class ChangeHub
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<ChangeEvent>>> _subs = new();

    public Subscription Subscribe(string orgId)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<ChangeEvent>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        _subs.GetOrAdd(orgId, _ => new ConcurrentDictionary<Guid, Channel<ChangeEvent>>())[id] = channel;
        return new Subscription(this, orgId, id, channel.Reader);
    }

    public void Publish(ChangeEvent evt)
    {
        if (!_subs.TryGetValue(evt.OrgId, out var subscribers)) return;
        foreach (var channel in subscribers.Values)
            channel.Writer.TryWrite(evt);
    }

    private void Unsubscribe(string orgId, Guid id)
    {
        if (!_subs.TryGetValue(orgId, out var subscribers)) return;
        if (subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
        if (subscribers.IsEmpty) _subs.TryRemove(orgId, out _);
    }

    public sealed class Subscription(ChangeHub hub, string orgId, Guid id, ChannelReader<ChangeEvent> reader) : IAsyncDisposable
    {
        public ChannelReader<ChangeEvent> Reader { get; } = reader;
        public ValueTask DisposeAsync()
        {
            hub.Unsubscribe(orgId, id);
            return ValueTask.CompletedTask;
        }
    }
}
