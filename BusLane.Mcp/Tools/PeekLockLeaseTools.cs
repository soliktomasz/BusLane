namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class PeekLockLeaseTools
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly IMcpEntityMetadataCache _metadataCache;
    private readonly IMcpMessageLeaseStore _leaseStore;
    private readonly McpToolExecutionContext _exec;

    public PeekLockLeaseTools(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        IMcpEntityMetadataCache metadataCache,
        IMcpMessageLeaseStore leaseStore,
        McpToolExecutionContext exec)
    {
        _resolver = resolver;
        _policy = policy;
        _metadataCache = metadataCache;
        _leaseStore = leaseStore;
        _exec = exec;
    }

    [McpServerTool(Name = "receive_locked_messages", Title = "Receive Peek-Lock Messages", ReadOnly = false, Idempotent = false, OpenWorld = true)]
    [Description("Receives messages (or deferred messages by sequenceNumbers) in peek-lock mode and returns opaque leaseId handles for subsequent settle_locked_message actions (complete, abandon, dead_letter, defer, renew_lock). Requires 'standard' MCP mode.")]
    public Task<string> ReceiveLockedMessagesAsync(
        [Description("Queue or topic name.")] string entityName,
        [Description("Optional subscription name for a topic.")] string? subscriptionName = null,
        [Description("Set true to receive from the dead-letter subqueue.")] bool deadLetter = false,
        [Description("Maximum messages to lock (1-20, default 5). Ignored when deferredSequenceNumbers is supplied.")] int count = 5,
        [Description("Optional deferred message sequence numbers to receive instead of normal receive.")] long[]? deferredSequenceNumbers = null,
        [Description("Optional session ID (required for session-enabled deferred receive).")] string? sessionId = null,
        [Description("Optional override for requiresSession (auto-detected if omitted).")] bool? requiresSession = null,
        [Description("Maximum body chars per message (default 4096).")] int maxBodyChars = McpToolExecutionContext.DefaultMaxBodyChars,
        [Description("Explicitly acknowledge locking messages on a Production connection.")] bool acknowledgeProduction = false,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "receive_locked_messages",
            $"entity={entityName},sub={subscriptionName},dlq={deadLetter},count={count},deferred={deferredSequenceNumbers?.Length ?? 0}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);

                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    resolved.Environment,
                    "receive_locked_messages",
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                var resolvedRequiresSession = await _metadataCache.ResolveRequiresSessionAsync(
                    resolved.Key, resolved.Operations, entityName, subscriptionName, requiresSession, ct);

                IReadOnlyList<ReceivedMessageInfo> received;
                if (deferredSequenceNumbers is { Length: > 0 })
                {
                    received = await resolved.Operations.ReceiveDeferredMessagesAsync(
                        entityName,
                        subscriptionName,
                        deferredSequenceNumbers.Distinct().Take(20),
                        resolvedRequiresSession,
                        sessionId,
                        ct);
                }
                else
                {
                    var clampedCount = Math.Clamp(count, 1, 20);
                    received = await resolved.Operations.ReceiveMessagesAsync(
                        entityName,
                        subscriptionName,
                        clampedCount,
                        deadLetter,
                        resolvedRequiresSession,
                        sessionId,
                        ct);
                }

                var leased = received.Select(item =>
                {
                    var lease = _leaseStore.Register(resolved.Key, resolved.Name, resolved.Environment, item);
                    return new
                    {
                        leaseId = lease.LeaseId,
                        lockedUntil = item.Message.LockedUntil,
                        message = McpToolExecutionContext.ToMessageDto(item.Message, maxBodyChars)
                    };
                }).ToList();

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    entityName,
                    subscriptionName,
                    deadLetter,
                    receivedCount = leased.Count,
                    leases = leased
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "settle_locked_message", Title = "Settle Peek-Lock Message", ReadOnly = false, Destructive = true, OpenWorld = true)]
    [Description("Settles a previously received peek-lock message by leaseId: 'complete', 'abandon', 'dead_letter', 'defer', or 'renew_lock'. Requires 'standard' MCP mode.")]
    public Task<string> SettleLockedMessageAsync(
        [Description("Lease ID returned by receive_locked_messages.")] string leaseId,
        [Description("Settlement action: 'complete', 'abandon', 'dead_letter', 'defer', or 'renew_lock'.")] string action,
        [Description("Optional dead-letter reason (when action='dead_letter').")] string? deadLetterReason = null,
        [Description("Optional dead-letter description (when action='dead_letter').")] string? deadLetterDescription = null,
        [Description("Explicitly acknowledge settling a message on a Production connection.")] bool acknowledgeProduction = false,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "settle_locked_message",
            $"leaseId={leaseId},action={action}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var lease = _leaseStore.GetRequired(leaseId);
                McpToolExecutionContext.RecordTarget(lease.ConnectionName, lease.Environment);
                var normalized = (action ?? string.Empty).Trim().ToLowerInvariant();

                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    lease.Environment,
                    "settle_locked_message",
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                var resolved = await _resolver.ResolveAsync(lease.ConnectionName, ct);

                switch (normalized)
                {
                    case "complete":
                        await resolved.Operations.CompleteMessageAsync(lease.ReceivedMessage, ct);
                        _leaseStore.TryRemove(leaseId, out _);
                        return ((object)new { ok = true, leaseId, action = "completed", lease.ReceivedMessage.Message.SequenceNumber }, lease.ConnectionName, (ConnectionEnvironment?)lease.Environment);

                    case "abandon":
                        await resolved.Operations.AbandonMessageAsync(lease.ReceivedMessage, ct);
                        _leaseStore.TryRemove(leaseId, out _);
                        return ((object)new { ok = true, leaseId, action = "abandoned", lease.ReceivedMessage.Message.SequenceNumber }, lease.ConnectionName, (ConnectionEnvironment?)lease.Environment);

                    case "dead_letter":
                    case "deadletter":
                        await resolved.Operations.DeadLetterMessageAsync(lease.ReceivedMessage, deadLetterReason, deadLetterDescription, ct);
                        _leaseStore.TryRemove(leaseId, out _);
                        return ((object)new { ok = true, leaseId, action = "dead_lettered", deadLetterReason, lease.ReceivedMessage.Message.SequenceNumber }, lease.ConnectionName, (ConnectionEnvironment?)lease.Environment);

                    case "defer":
                        await resolved.Operations.DeferMessageAsync(lease.ReceivedMessage, ct);
                        _leaseStore.TryRemove(leaseId, out _);
                        return ((object)new { ok = true, leaseId, action = "deferred", lease.ReceivedMessage.Message.SequenceNumber }, lease.ConnectionName, (ConnectionEnvironment?)lease.Environment);

                    case "renew_lock":
                    case "renew":
                        var newLockedUntil = await resolved.Operations.RenewMessageLockAsync(lease.ReceivedMessage, ct);
                        return ((object)new { ok = true, leaseId, action = "lock_renewed", lockedUntil = newLockedUntil }, lease.ConnectionName, (ConnectionEnvironment?)lease.Environment);

                    default:
                        throw new McpToolException(
                            "INVALID_ACTION",
                            $"Unsupported settlement action '{action}'. Use complete, abandon, dead_letter, defer, or renew_lock.");
                }
            },
            ct);
    }

    [McpServerTool(Name = "list_active_leases", Title = "List Active Peek-Lock Leases", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists currently held in-memory peek-lock message leases and their remaining lock time.")]
    public Task<string> ListActiveLeasesAsync(CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_active_leases",
            null,
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                await _leaseStore.CleanupExpiredAsync();
                var leases = _leaseStore.ListActive();

                return ((object)new
                {
                    ok = true,
                    activeCount = leases.Count,
                    leases
                }, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }
}
