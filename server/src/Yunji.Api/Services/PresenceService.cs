using System.Collections.Concurrent;

namespace Yunji.Api.Services;

/// <summary>内存中的在线/正在编辑状态（45 秒无心跳视为离线）。单实例有效。</summary>
public sealed class PresenceService
{
    public sealed record Entry(string OrgId, string AccountId, string DeviceId, string? ItemId, DateTime SeenAt);

    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(45);
    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    private static string Key(string orgId, string accountId, string deviceId) => $"{orgId}|{accountId}|{deviceId}";

    public void Touch(string orgId, string accountId, string deviceId, string? itemId)
        => _entries[Key(orgId, accountId, deviceId)] = new Entry(orgId, accountId, deviceId, itemId, DateTime.UtcNow);

    public IReadOnlyList<Entry> List(string orgId)
    {
        var cutoff = DateTime.UtcNow - Ttl;
        foreach (var pair in _entries)
        {
            if (pair.Value.SeenAt < cutoff) _entries.TryRemove(pair.Key, out _);
        }
        return _entries.Values
            .Where(e => e.OrgId == orgId && e.SeenAt >= cutoff)
            .OrderBy(e => e.SeenAt)
            .ToList();
    }
}
