namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.ServiceBus;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class ReplayAndRemediationTools
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly IMcpConfirmationTokenService _confirmationTokens;
    private readonly IMcpEntityMetadataCache _metadataCache;
    private readonly IMessageReplayService _replayService;
    private readonly IReplayAuditStore _replayAuditStore;
    private readonly McpToolExecutionContext _exec;

    public ReplayAndRemediationTools(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        IMcpConfirmationTokenService confirmationTokens,
        IMcpEntityMetadataCache metadataCache,
        IMessageReplayService replayService,
        IReplayAuditStore replayAuditStore,
        McpToolExecutionContext exec)
    {
        _resolver = resolver;
        _policy = policy;
        _confirmationTokens = confirmationTokens;
        _metadataCache = metadataCache;
        _replayService = replayService;
        _replayAuditStore = replayAuditStore;
        _exec = exec;
    }

    [McpServerTool(Name = "preview_replay_message", Title = "Preview Single-Message Replay", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Builds a validated replay preview (validation errors, warnings, field changes) for cloning and replaying a single message to a destination queue or topic, and returns a short-lived confirmationToken for execute_replay_message.")]
    public Task<string> PreviewReplayMessageAsync(
        [Description("Source queue or topic name.")] string sourceEntityName,
        [Description("Source message sequence number.")] long sourceSequenceNumber,
        [Description("Destination queue or topic name (defaults to sourceEntityName).")] string? destinationEntityName = null,
        [Description("Optional source subscription name.")] string? sourceSubscriptionName = null,
        [Description("Whether the source message is in the dead-letter subqueue.")] bool sourceDeadLetter = false,
        [Description("Optional replacement body text.")] string? bodyOverride = null,
        [Description("Optional replacement sessionId.")] string? sessionIdOverride = null,
        [Description("Optional replacement correlationId.")] string? correlationIdOverride = null,
        [Description("Optional replacement subject.")] string? subjectOverride = null,
        [Description("Optional future UTC ISO-8601 time to schedule the replayed message.")] DateTimeOffset? scheduledEnqueueTime = null,
        [Description("Optional source connection name/ID.")] string? sourceConnection = null,
        [Description("Optional destination connection name/ID (defaults to sourceConnection).")] string? destinationConnection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "preview_replay_message",
            $"src={sourceEntityName}#{sourceSequenceNumber},dst={destinationEntityName ?? sourceEntityName}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);

                var (srcConn, dstConn, request, preview) = await BuildReplayRequestAndPreviewAsync(
                    sourceConnection, destinationConnection, sourceEntityName, sourceSubscriptionName,
                    sourceDeadLetter, sourceSequenceNumber, destinationEntityName, bodyOverride,
                    sessionIdOverride, correlationIdOverride, subjectOverride, scheduledEnqueueTime, ct);

                var fingerprint = BuildReplayFingerprint(srcConn.Key, dstConn.Key, sourceEntityName, sourceSequenceNumber, request);
                ConfirmationTokenInfo? token = preview.IsValid
                    ? _confirmationTokens.Issue("execute_replay_message", fingerprint)
                    : null;

                return ((object)new
                {
                    ok = true,
                    isValid = preview.IsValid,
                    sourceConnection = srcConn.Name,
                    destinationConnection = dstConn.Name,
                    destinationEnvironment = dstConn.Environment,
                    destinationEntity = request.Destination.EntityName,
                    confirmationToken = token?.Token,
                    confirmationExpiresAt = token?.ExpiresAt,
                    validationErrors = preview.ValidationErrors,
                    warnings = preview.Warnings,
                    changes = preview.Changes
                }, dstConn.Name, (ConnectionEnvironment?)dstConn.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "execute_replay_message", Title = "Execute Single-Message Replay", ReadOnly = false, Idempotent = false, OpenWorld = true)]
    [Description("Replays one message using BusLane's rate-limited MessageReplayService and records an entry in the replay audit store. Always requires confirmationToken from preview_replay_message and 'standard' MCP mode.")]
    public Task<string> ExecuteReplayMessageAsync(
        [Description("Confirmation token obtained from preview_replay_message.")] string confirmationToken,
        [Description("Source queue or topic name.")] string sourceEntityName,
        [Description("Source message sequence number.")] long sourceSequenceNumber,
        [Description("Destination queue or topic name (defaults to sourceEntityName).")] string? destinationEntityName = null,
        [Description("Optional source subscription name.")] string? sourceSubscriptionName = null,
        [Description("Whether the source message is in the dead-letter subqueue.")] bool sourceDeadLetter = false,
        [Description("Optional replacement body text (must match preview).")] string? bodyOverride = null,
        [Description("Optional replacement sessionId (must match preview).")] string? sessionIdOverride = null,
        [Description("Optional replacement correlationId (must match preview).")] string? correlationIdOverride = null,
        [Description("Optional replacement subject (must match preview).")] string? subjectOverride = null,
        [Description("Optional future UTC schedule time (must match preview).")] DateTimeOffset? scheduledEnqueueTime = null,
        [Description("Explicitly acknowledge replaying into a Production destination.")] bool acknowledgeProduction = false,
        [Description("Optional source connection name/ID.")] string? sourceConnection = null,
        [Description("Optional destination connection name/ID (defaults to sourceConnection).")] string? destinationConnection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "execute_replay_message",
            $"src={sourceEntityName}#{sourceSequenceNumber},dst={destinationEntityName ?? sourceEntityName}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);

                var (srcConn, dstConn, request, _) = await BuildReplayRequestAndPreviewAsync(
                    sourceConnection, destinationConnection, sourceEntityName, sourceSubscriptionName,
                    sourceDeadLetter, sourceSequenceNumber, destinationEntityName, bodyOverride,
                    sessionIdOverride, correlationIdOverride, subjectOverride, scheduledEnqueueTime, ct);

                var fingerprint = BuildReplayFingerprint(srcConn.Key, dstConn.Key, sourceEntityName, sourceSequenceNumber, request);

                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    dstConn.Environment,
                    "execute_replay_message",
                    requiresConfirmation: true,
                    confirmationToken: confirmationToken,
                    confirmationFingerprint: fingerprint,
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                var confirmedRequest = request with
                {
                    IsConfirmed = true,
                    IsProductionAcknowledged = acknowledgeProduction
                };

                var result = await _replayService.ReplayAsync(dstConn.Operations, confirmedRequest, ct);

                return ((object)new
                {
                    ok = result.IsSuccess,
                    result.IsScheduled,
                    result.Message,
                    result.ScheduledSequenceNumber,
                    result.ValidationErrors,
                    result.AuditWarning
                }, dstConn.Name, (ConnectionEnvironment?)dstConn.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "resubmit_dead_letters", Title = "Resubmit Dead-Letter Messages", ReadOnly = false, Destructive = true, OpenWorld = true)]
    [Description("Resubmits specific dead-letter messages (by sequence numbers) back to the main queue or topic and removes them from the DLQ. Run with dryRun=true first to preview and obtain a confirmationToken. Requires 'standard' MCP mode.")]
    public Task<string> ResubmitDeadLettersAsync(
        [Description("Queue or topic name.")] string entityName,
        [Description("Dead-letter message sequence numbers to resubmit (1-50).")] long[] sequenceNumbers,
        [Description("Optional subscription name for a topic.")] string? subscriptionName = null,
        [Description("Set true to inspect target messages and issue a confirmationToken without mutating the DLQ.")] bool dryRun = true,
        [Description("Confirmation token from dryRun=true (required when dryRun=false).")] string? confirmationToken = null,
        [Description("Explicitly acknowledge resubmitting DLQ messages in Production.")] bool acknowledgeProduction = false,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "resubmit_dead_letters",
            $"entity={entityName},sub={subscriptionName},count={sequenceNumbers?.Length ?? 0},dryRun={dryRun}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);

                if (sequenceNumbers is null || sequenceNumbers.Length == 0 || sequenceNumbers.Length > 50)
                {
                    throw new McpToolException(
                        "INVALID_ARGUMENT",
                        "Provide between 1 and 50 dead-letter sequence numbers to resubmit.");
                }

                var resolved = await _resolver.ResolveAsync(connection, ct);
                var distinctSeqs = sequenceNumbers.Distinct().OrderBy(static s => s).ToList();
                var targetMessages = new List<MessageInfo>();

                foreach (var seq in distinctSeqs)
                {
                    var peeked = (await resolved.Operations.PeekMessagesAsync(
                        entityName, subscriptionName, 1, seq, deadLetter: true, requiresSession: false, null, ct)).ToList();
                    var exact = peeked.FirstOrDefault(m => m.SequenceNumber == seq);
                    if (exact != null)
                    {
                        targetMessages.Add(exact);
                    }
                }

                var missingSeqs = distinctSeqs.Except(targetMessages.Select(m => m.SequenceNumber)).ToList();
                var fingerprint = McpConfirmationTokenService.BuildFingerprint(
                    resolved.Key, entityName, subscriptionName, string.Join(",", distinctSeqs));

                if (dryRun)
                {
                    var token = targetMessages.Count > 0
                        ? _confirmationTokens.Issue("resubmit_dead_letters", fingerprint)
                        : null;

                    return ((object)new
                    {
                        ok = true,
                        dryRun = true,
                        connection = resolved.Name,
                        environment = resolved.Environment,
                        entityName,
                        subscriptionName,
                        requestedCount = distinctSeqs.Count,
                        foundCount = targetMessages.Count,
                        missingSequenceNumbers = missingSeqs,
                        confirmationToken = token?.Token,
                        confirmationExpiresAt = token?.ExpiresAt,
                        targets = targetMessages.Select(m => new
                        {
                            m.SequenceNumber,
                            m.MessageId,
                            m.CorrelationId,
                            m.DeadLetterReason,
                            m.BodyPreview
                        }).ToList()
                    }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                }

                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    resolved.Environment,
                    "resubmit_dead_letters",
                    requiresConfirmation: true,
                    confirmationToken: confirmationToken,
                    confirmationFingerprint: fingerprint,
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                if (targetMessages.Count == 0)
                {
                    throw new McpToolException("MESSAGES_NOT_FOUND", "None of the specified dead-letter sequence numbers were found.");
                }

                var execution = await resolved.Operations.ResubmitDeadLetterMessagesDetailedAsync(
                    entityName,
                    subscriptionName,
                    targetMessages,
                    progress: null,
                    ct);

                return ((object)new
                {
                    ok = execution.Status == BulkOperationCompletionStatus.Succeeded,
                    connection = resolved.Name,
                    status = execution.Status,
                    summary = execution.FinalSummary,
                    execution.RequestedCount,
                    execution.SucceededCount,
                    execution.FailedCount,
                    execution.RetryableFailureCount,
                    execution.NonRetryableFailureCount,
                    failures = execution.ClassifiedFailures
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "list_replay_audit", Title = "List Replay Audit History", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Reads recent message replay outcomes from BusLane's local replay audit store.")]
    public Task<string> ListReplayAuditAsync(
        [Description("Maximum audit entries to return (1-100, default 25).")] int maxEntries = 25,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_replay_audit",
            $"maxEntries={maxEntries}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var clamped = Math.Clamp(maxEntries, 1, 100);
                var entries = (await _replayAuditStore.LoadAsync(ct))
                    .OrderByDescending(e => e.Timestamp)
                    .Take(clamped)
                    .ToList();

                return ((object)new
                {
                    ok = true,
                    count = entries.Count,
                    entries
                }, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }

    private async Task<(ResolvedMcpConnection SourceConn, ResolvedMcpConnection DestConn, ReplayRequest Request, ReplayPreview Preview)> BuildReplayRequestAndPreviewAsync(
        string? sourceConnection,
        string? destinationConnection,
        string sourceEntityName,
        string? sourceSubscriptionName,
        bool sourceDeadLetter,
        long sourceSequenceNumber,
        string? destinationEntityName,
        string? bodyOverride,
        string? sessionIdOverride,
        string? correlationIdOverride,
        string? subjectOverride,
        DateTimeOffset? scheduledEnqueueTime,
        CancellationToken ct)
    {
        var srcConn = await _resolver.ResolveAsync(sourceConnection, ct);
        var dstConn = string.IsNullOrWhiteSpace(destinationConnection)
            ? srcConn
            : await _resolver.ResolveAsync(destinationConnection, ct);

        var srcRequiresSession = await _metadataCache.ResolveRequiresSessionAsync(
            srcConn.Key, srcConn.Operations, sourceEntityName, sourceSubscriptionName, null, ct);

        var peeked = (await srcConn.Operations.PeekMessagesAsync(
            sourceEntityName, sourceSubscriptionName, 1, sourceSequenceNumber, sourceDeadLetter,
            srcRequiresSession && !sourceDeadLetter, null, ct)).ToList();

        var sourceMsg = peeked.FirstOrDefault(m => m.SequenceNumber == sourceSequenceNumber)
            ?? throw new McpToolException(
                "MESSAGE_NOT_FOUND",
                $"Source message #{sourceSequenceNumber} was not found in '{sourceEntityName}'.");

        var destEntity = string.IsNullOrWhiteSpace(destinationEntityName) ? sourceEntityName : destinationEntityName.Trim();
        var destQueue = await dstConn.Operations.GetQueueInfoAsync(destEntity, ct);
        var destTopic = destQueue == null ? await dstConn.Operations.GetTopicInfoAsync(destEntity, ct) : null;
        var destType = destQueue != null ? "Queue" : destTopic != null ? "Topic" : "Queue";
        var destRequiresSession = destQueue?.RequiresSession ?? false;

        var corrMsg = new CorrelationMessage(
            CorrelationMessageSource.Loaded,
            srcConn.Name,
            srcConn.Environment,
            sourceEntityName,
            string.IsNullOrWhiteSpace(sourceSubscriptionName) ? "Queue" : "Subscription",
            string.IsNullOrWhiteSpace(sourceSubscriptionName) ? null : sourceEntityName,
            sourceSubscriptionName,
            sourceMsg.MessageId,
            sourceMsg.CorrelationId,
            sourceMsg.SessionId,
            sourceMsg.ContentType,
            sourceMsg.Body,
            sourceMsg.EnqueuedTime,
            sourceMsg.SequenceNumber,
            new Dictionary<string, object>(sourceMsg.Properties, StringComparer.Ordinal),
            sourceMsg.Subject,
            sourceMsg.To,
            sourceMsg.ReplyTo,
            sourceMsg.ReplyToSessionId,
            sourceMsg.PartitionKey,
            sourceMsg.TimeToLive)
        {
            IsBodyIntact = sourceMsg.IsBodyIntact
        };

        var destination = new ReplayDestination(
            dstConn.Name,
            dstConn.Environment,
            destEntity,
            destType,
            destRequiresSession);

        var baseRequest = _replayService.CreateRequest(corrMsg, destination);
        var request = baseRequest with
        {
            Body = bodyOverride ?? baseRequest.Body,
            SessionId = sessionIdOverride ?? baseRequest.SessionId,
            CorrelationId = correlationIdOverride ?? baseRequest.CorrelationId,
            Subject = subjectOverride ?? baseRequest.Subject,
            ScheduledEnqueueTime = scheduledEnqueueTime?.ToUniversalTime()
        };

        var preview = _replayService.Preview(request);
        return (srcConn, dstConn, request, preview);
    }

    private static string BuildReplayFingerprint(
        string srcKey,
        string dstKey,
        string srcEntity,
        long srcSeq,
        ReplayRequest request)
    {
        return McpConfirmationTokenService.BuildFingerprint(
            srcKey,
            dstKey,
            srcEntity,
            srcSeq.ToString(),
            request.Destination.EntityName,
            request.Body,
            request.SessionId,
            request.CorrelationId,
            request.Subject,
            request.ScheduledEnqueueTime?.ToString("O"));
    }
}
