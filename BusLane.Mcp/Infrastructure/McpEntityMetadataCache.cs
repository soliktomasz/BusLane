namespace BusLane.Mcp.Infrastructure;

using System.Collections.Concurrent;
using BusLane.Services.ServiceBus;

/// <summary>
/// Short-TTL cache for entity session requirements so agents don't need to supply requiresSession manually.
/// </summary>
public interface IMcpEntityMetadataCache
{
    Task<bool> ResolveRequiresSessionAsync(
        string connectionKey,
        IServiceBusOperations operations,
        string entityName,
        string? subscription,
        bool? explicitRequiresSession,
        CancellationToken ct = default);

    void Invalidate(string connectionKey);
}

public sealed class McpEntityMetadataCache : IMcpEntityMetadataCache
{
    private static readonly TimeSpan EntryTtl = TimeSpan.FromSeconds(60);

    private sealed record CachedSessionFlag(bool RequiresSession, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, CachedSessionFlag> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _timeProvider;

    public McpEntityMetadataCache(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<bool> ResolveRequiresSessionAsync(
        string connectionKey,
        IServiceBusOperations operations,
        string entityName,
        string? subscription,
        bool? explicitRequiresSession,
        CancellationToken ct = default)
    {
        if (explicitRequiresSession.HasValue)
        {
            return explicitRequiresSession.Value;
        }

        var cacheKey = $"{connectionKey}|{entityName}|{subscription ?? string.Empty}";
        var now = _timeProvider.GetUtcNow();
        if (_cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
        {
            return cached.RequiresSession;
        }

        var requiresSession = false;
        try
        {
            if (string.IsNullOrWhiteSpace(subscription))
            {
                var queue = await operations.GetQueueInfoAsync(entityName, ct);
                requiresSession = queue?.RequiresSession ?? false;
            }
            else
            {
                var subs = await operations.GetSubscriptionsAsync(entityName, ct);
                var sub = subs.FirstOrDefault(s =>
                    string.Equals(s.Name, subscription, StringComparison.OrdinalIgnoreCase));
                requiresSession = sub?.RequiresSession ?? false;
            }
        }
        catch
        {
            // Fall back to false if metadata lookup lacks management permissions (Listen-only SAS keys).
            return false;
        }

        _cache[cacheKey] = new CachedSessionFlag(requiresSession, now.Add(EntryTtl));
        return requiresSession;
    }

    public void Invalidate(string connectionKey)
    {
        var prefix = $"{connectionKey}|";
        foreach (var key in _cache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _cache.TryRemove(key, out _);
            }
        }
    }
}
