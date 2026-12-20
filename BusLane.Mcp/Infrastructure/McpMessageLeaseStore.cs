namespace BusLane.Mcp.Infrastructure;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using BusLane.Models;

/// <summary>
/// Tracked peek-lock message held in server memory until settled, expired, or server shutdown.
/// </summary>
public sealed record McpMessageLease(
    string LeaseId,
    string ConnectionKey,
    string ConnectionName,
    ConnectionEnvironment Environment,
    ReceivedMessageInfo ReceivedMessage,
    DateTimeOffset AcquiredAt);

public sealed record McpLeaseSummary(
    string LeaseId,
    string ConnectionName,
    string EntityName,
    string? SubscriptionName,
    bool IsDeadLetter,
    string MessageId,
    long SequenceNumber,
    string? SessionId,
    DateTimeOffset? LockedUntil,
    double? SecondsRemaining);

/// <summary>
/// Bounded registry for peek-lock received messages, ensuring session leases are always disposed on settlement or expiry.
/// </summary>
public interface IMcpMessageLeaseStore : IAsyncDisposable
{
    McpMessageLease Register(
        string connectionKey,
        string connectionName,
        ConnectionEnvironment environment,
        ReceivedMessageInfo receivedMessage);

    McpMessageLease GetRequired(string leaseId);
    bool TryRemove(string leaseId, out McpMessageLease? lease);
    IReadOnlyList<McpLeaseSummary> ListActive();
    Task CleanupExpiredAsync();
}

public sealed class McpMessageLeaseStore : IMcpMessageLeaseStore
{
    private const int MaxActiveLeases = 200;

    private readonly ConcurrentDictionary<string, McpMessageLease> _leases = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public McpMessageLeaseStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public McpMessageLease Register(
        string connectionKey,
        string connectionName,
        ConnectionEnvironment environment,
        ReceivedMessageInfo receivedMessage)
    {
        ArgumentNullException.ThrowIfNull(receivedMessage);

        PurgeExpiredSync();

        if (_leases.Count >= MaxActiveLeases)
        {
            throw new McpToolException(
                "LEASE_LIMIT_REACHED",
                $"Maximum active peek-lock lease limit ({MaxActiveLeases}) reached.",
                "Settle or abandon existing leases (call list_active_leases and settle_locked_message) before receiving more locked messages.");
        }

        var leaseId = $"lease_{Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}";
        var lease = new McpMessageLease(
            leaseId,
            connectionKey,
            connectionName,
            environment,
            receivedMessage,
            _timeProvider.GetUtcNow());

        _leases[leaseId] = lease;
        return lease;
    }

    public McpMessageLease GetRequired(string leaseId)
    {
        PurgeExpiredSync();

        if (string.IsNullOrWhiteSpace(leaseId) || !_leases.TryGetValue(leaseId.Trim(), out var lease))
        {
            throw new McpToolException(
                "LEASE_NOT_FOUND",
                $"Peek-lock lease '{leaseId}' was not found or has expired.",
                "Call list_active_leases to inspect currently held leases, or call receive_locked_messages again.");
        }

        return lease;
    }

    public bool TryRemove(string leaseId, out McpMessageLease? lease)
    {
        return _leases.TryRemove(leaseId.Trim(), out lease);
    }

    public IReadOnlyList<McpLeaseSummary> ListActive()
    {
        PurgeExpiredSync();
        var now = _timeProvider.GetUtcNow();

        return _leases.Values
            .OrderBy(l => l.AcquiredAt)
            .Select(l =>
            {
                var lockedUntil = l.ReceivedMessage.LockedUntil;
                double? remaining = lockedUntil.HasValue
                    ? Math.Round(Math.Max(0, (lockedUntil.Value - now).TotalSeconds), 1)
                    : null;

                return new McpLeaseSummary(
                    l.LeaseId,
                    l.ConnectionName,
                    l.ReceivedMessage.EntityName,
                    l.ReceivedMessage.SubscriptionName,
                    l.ReceivedMessage.DeadLetter,
                    l.ReceivedMessage.Message.MessageId,
                    l.ReceivedMessage.Message.SequenceNumber,
                    l.ReceivedMessage.SessionId ?? l.ReceivedMessage.Message.SessionId,
                    lockedUntil,
                    remaining);
            })
            .ToList();
    }

    public async Task CleanupExpiredAsync()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var kvp in _leases)
        {
            var lockedUntil = kvp.Value.ReceivedMessage.LockedUntil;
            if (lockedUntil.HasValue && lockedUntil.Value <= now)
            {
                if (_leases.TryRemove(kvp.Key, out var expired))
                {
                    await ReleaseLeaseSafelyAsync(expired);
                }
            }
        }
    }

    private void PurgeExpiredSync()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var kvp in _leases)
        {
            var lockedUntil = kvp.Value.ReceivedMessage.LockedUntil;
            if (lockedUntil.HasValue && lockedUntil.Value <= now)
            {
                if (_leases.TryRemove(kvp.Key, out var expired))
                {
                    _ = ReleaseLeaseSafelyAsync(expired);
                }
            }
        }
    }

    private static async Task ReleaseLeaseSafelyAsync(McpMessageLease lease)
    {
        if (lease.ReceivedMessage.SessionReceiverLease != null)
        {
            try
            {
                await lease.ReceivedMessage.SessionReceiverLease.ReleaseSettlementAsync();
            }
            catch
            {
                // Best-effort cleanup of expired session receivers.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var kvp in _leases)
        {
            if (_leases.TryRemove(kvp.Key, out var lease))
            {
                await ReleaseLeaseSafelyAsync(lease);
            }
        }
    }
}
