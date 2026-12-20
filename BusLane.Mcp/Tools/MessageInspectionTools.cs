namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using System.Text.RegularExpressions;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Services.ServiceBus;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class MessageInspectionTools
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly IMcpEntityMetadataCache _metadataCache;
    private readonly ICorrelationMessageComparisonService _comparisonService;
    private readonly IDesktopBridgeClient _bridge;
    private readonly McpToolExecutionContext _exec;

    public MessageInspectionTools(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        IMcpEntityMetadataCache metadataCache,
        ICorrelationMessageComparisonService comparisonService,
        IDesktopBridgeClient bridge,
        McpToolExecutionContext exec)
    {
        _resolver = resolver;
        _policy = policy;
        _metadataCache = metadataCache;
        _comparisonService = comparisonService;
        _bridge = bridge;
        _exec = exec;
    }

    [McpServerTool(Name = "peek_messages", Title = "Peek Messages (Read-Only)", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Peeks messages without locking or consuming them. Supports queues, topic subscriptions, dead-letter subqueues, session filtering, pagination via fromSequenceNumber, and bounded body truncation.")]
    public Task<string> PeekMessagesAsync(
        [Description("Queue or topic name.")] string entityName,
        [Description("Optional subscription name for a topic.")] string? subscriptionName = null,
        [Description("Set true to peek from the dead-letter subqueue.")] bool deadLetter = false,
        [Description("Maximum messages to return (1-50, default 20).")] int count = 20,
        [Description("Optional starting sequence number for pagination.")] long? fromSequenceNumber = null,
        [Description("Optional session ID filter for session-enabled entities.")] string? sessionId = null,
        [Description("Optional override for whether the entity requires sessions (auto-detected if omitted).")] bool? requiresSession = null,
        [Description("Maximum characters of each message body to return (64-65536, default 4096).")] int maxBodyChars = McpToolExecutionContext.DefaultMaxBodyChars,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "peek_messages",
            $"entity={entityName},sub={subscriptionName},dlq={deadLetter},count={count},fromSeq={fromSequenceNumber}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var clampedCount = Math.Clamp(count, 1, 50);

                var resolvedRequiresSession = await _metadataCache.ResolveRequiresSessionAsync(
                    resolved.Key,
                    resolved.Operations,
                    entityName,
                    subscriptionName,
                    requiresSession,
                    ct);

                var messages = (await resolved.Operations.PeekMessagesAsync(
                    entityName,
                    subscriptionName,
                    clampedCount,
                    fromSequenceNumber,
                    deadLetter,
                    resolvedRequiresSession,
                    sessionId,
                    ct)).ToList();

                var dtos = messages.Select(m => McpToolExecutionContext.ToMessageDto(m, maxBodyChars)).ToList();
                long? nextSequenceNumber = messages.Count > 0 ? messages[^1].SequenceNumber + 1 : null;

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    entityName,
                    subscriptionName,
                    deadLetter,
                    requiresSession = resolvedRequiresSession,
                    returnedCount = dtos.Count,
                    nextSequenceNumber,
                    messages = dtos
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "search_messages", Title = "Search Messages (Server-Side Filter)", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Peeks up to scanLimit messages and filters them server-side by body text/regex, correlationId, messageId, sessionId, subject, deadLetterReason, application property, or enqueue time window, returning only matching hits to protect context size.")]
    public Task<string> SearchMessagesAsync(
        [Description("Queue or topic name.")] string entityName,
        [Description("Optional subscription name for a topic.")] string? subscriptionName = null,
        [Description("Set true to search the dead-letter subqueue.")] bool deadLetter = false,
        [Description("Case-insensitive substring to match in message body.")] string? bodyContains = null,
        [Description("Optional .NET regex pattern to match in message body (1s timeout).")] string? bodyRegex = null,
        [Description("Exact or partial CorrelationId filter.")] string? correlationId = null,
        [Description("Exact or partial MessageId filter.")] string? messageId = null,
        [Description("Exact SessionId filter.")] string? sessionId = null,
        [Description("Case-insensitive substring filter on Subject/Label.")] string? subjectContains = null,
        [Description("Case-insensitive substring filter on DeadLetterReason or DeadLetterErrorDescription.")] string? deadLetterReasonContains = null,
        [Description("Optional application property key to require or match.")] string? propertyKey = null,
        [Description("Optional substring value to match on propertyKey.")] string? propertyValueContains = null,
        [Description("Optional ISO-8601 UTC lower bound for EnqueuedTime.")] DateTimeOffset? enqueuedAfter = null,
        [Description("Optional ISO-8601 UTC upper bound for EnqueuedTime.")] DateTimeOffset? enqueuedBefore = null,
        [Description("Optional starting sequence number.")] long? fromSequenceNumber = null,
        [Description("Maximum messages to scan from broker (1-500, default 200).")] int scanLimit = 200,
        [Description("Maximum matching messages to return (1-50, default 25).")] int maxResults = 25,
        [Description("Maximum body chars per match (default 4096).")] int maxBodyChars = McpToolExecutionContext.DefaultMaxBodyChars,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "search_messages",
            $"entity={entityName},sub={subscriptionName},dlq={deadLetter},scanLimit={scanLimit}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var clampedScan = Math.Clamp(scanLimit, 1, 500);
                var clampedMaxResults = Math.Clamp(maxResults, 1, 50);

                Regex? compiledRegex = null;
                if (!string.IsNullOrWhiteSpace(bodyRegex))
                {
                    try
                    {
                        compiledRegex = new Regex(bodyRegex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                    }
                    catch (ArgumentException ex)
                    {
                        throw new McpToolException("INVALID_REGEX", $"Invalid bodyRegex pattern: {ex.Message}");
                    }
                }

                var requiresSession = await _metadataCache.ResolveRequiresSessionAsync(
                    resolved.Key,
                    resolved.Operations,
                    entityName,
                    subscriptionName,
                    null,
                    ct);

                var scanned = await PeekBatchWindowAsync(
                    resolved.Operations,
                    entityName,
                    subscriptionName,
                    deadLetter,
                    requiresSession,
                    sessionId,
                    fromSequenceNumber,
                    clampedScan,
                    ct);

                var matches = new List<McpMessageDto>();
                foreach (var msg in scanned)
                {
                    if (!MatchesFilters(
                        msg,
                        bodyContains,
                        compiledRegex,
                        correlationId,
                        messageId,
                        sessionId,
                        subjectContains,
                        deadLetterReasonContains,
                        propertyKey,
                        propertyValueContains,
                        enqueuedAfter,
                        enqueuedBefore))
                    {
                        continue;
                    }

                    matches.Add(McpToolExecutionContext.ToMessageDto(msg, maxBodyChars));
                    if (matches.Count >= clampedMaxResults)
                    {
                        break;
                    }
                }

                long? lastScannedSequence = scanned.Count > 0 ? scanned[^1].SequenceNumber : null;

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    entityName,
                    subscriptionName,
                    deadLetter,
                    scannedCount = scanned.Count,
                    matchedCount = matches.Count,
                    truncatedByMaxResults = matches.Count >= clampedMaxResults,
                    nextScanSequenceNumber = lastScannedSequence.HasValue ? lastScannedSequence.Value + 1 : (long?)null,
                    matches
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "analyze_dead_letters", Title = "Analyze Dead-Letter Queue", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Peeks a sample of dead-letter messages and clusters them by DeadLetterReason, DeadLetterErrorDescription, Subject, and SessionId with delivery-count stats, time ranges, and representative sample sequence numbers for rapid root-cause triage.")]
    public Task<string> AnalyzeDeadLettersAsync(
        [Description("Queue or topic name.")] string entityName,
        [Description("Optional subscription name for a topic.")] string? subscriptionName = null,
        [Description("Number of DLQ messages to sample (1-300, default 100).")] int sampleSize = 100,
        [Description("Maximum representative sample messages per failure cluster (1-5, default 2).")] int samplesPerCluster = 2,
        [Description("Maximum body preview chars per sample (default 1024).")] int sampleBodyChars = 1024,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "analyze_dead_letters",
            $"entity={entityName},sub={subscriptionName},sampleSize={sampleSize}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var clampedSample = Math.Clamp(sampleSize, 1, 300);
                var clampedPerCluster = Math.Clamp(samplesPerCluster, 1, 5);

                var messages = await PeekBatchWindowAsync(
                    resolved.Operations,
                    entityName,
                    subscriptionName,
                    deadLetter: true,
                    requiresSession: false,
                    sessionId: null,
                    fromSequenceNumber: null,
                    maxToScan: clampedSample,
                    ct);

                var clusters = messages
                    .GroupBy(m => new
                    {
                        Reason = string.IsNullOrWhiteSpace(m.DeadLetterReason) ? "<none>" : m.DeadLetterReason.Trim(),
                        Error = string.IsNullOrWhiteSpace(m.DeadLetterErrorDescription) ? "<none>" : Truncate(m.DeadLetterErrorDescription.Trim(), 160),
                        Subject = string.IsNullOrWhiteSpace(m.Subject) ? "<none>" : m.Subject.Trim()
                    })
                    .OrderByDescending(g => g.Count())
                    .Select(g => new
                    {
                        reason = g.Key.Reason,
                        errorDescription = g.Key.Error,
                        subject = g.Key.Subject,
                        count = g.Count(),
                        percentage = messages.Count > 0 ? Math.Round(g.Count() * 100.0 / messages.Count, 1) : 0,
                        earliestEnqueued = g.Min(m => m.EnqueuedTime),
                        latestEnqueued = g.Max(m => m.EnqueuedTime),
                        avgDeliveryCount = Math.Round(g.Average(m => m.DeliveryCount), 2),
                        distinctSessionIds = g.Select(m => m.SessionId).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Take(10).ToList(),
                        sequenceNumbers = g.Select(m => m.SequenceNumber).Take(50).ToList(),
                        samples = g.Take(clampedPerCluster)
                            .Select(m => McpToolExecutionContext.ToMessageDto(m, sampleBodyChars))
                            .ToList()
                    })
                    .ToList();

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    entityName,
                    subscriptionName,
                    sampledCount = messages.Count,
                    clusterCount = clusters.Count,
                    earliestEnqueued = messages.Count > 0 ? messages.Min(m => m.EnqueuedTime) : (DateTimeOffset?)null,
                    latestEnqueued = messages.Count > 0 ? messages.Max(m => m.EnqueuedTime) : (DateTimeOffset?)null,
                    clusters
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "compare_messages", Title = "Compare Two Messages", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Compares two Service Bus messages by entity and sequence number using BusLane's normalized JSON/text body diff, system field diff, application property diff, and enqueue time delta.")]
    public Task<string> CompareMessagesAsync(
        [Description("First message entity (queue or topic name).")] string firstEntityName,
        [Description("First message sequence number.")] long firstSequenceNumber,
        [Description("Second message entity (queue or topic name).")] string secondEntityName,
        [Description("Second message sequence number.")] long secondSequenceNumber,
        [Description("Optional subscription name for the first message.")] string? firstSubscriptionName = null,
        [Description("Whether the first message is in the dead-letter subqueue.")] bool firstDeadLetter = false,
        [Description("Optional subscription name for the second message.")] string? secondSubscriptionName = null,
        [Description("Whether the second message is in the dead-letter subqueue.")] bool secondDeadLetter = false,
        [Description("Optional connection name/ID for the first message.")] string? firstConnection = null,
        [Description("Optional connection name/ID for the second message (defaults to firstConnection).")] string? secondConnection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "compare_messages",
            $"first={firstEntityName}#{firstSequenceNumber},second={secondEntityName}#{secondSequenceNumber}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var conn1 = await _resolver.ResolveAsync(firstConnection, ct);
                var conn2 = string.IsNullOrWhiteSpace(secondConnection)
                    ? conn1
                    : await _resolver.ResolveAsync(secondConnection, ct);

                var msg1 = await FetchSingleBySequenceAsync(conn1, firstEntityName, firstSubscriptionName, firstDeadLetter, firstSequenceNumber, ct);
                var msg2 = await FetchSingleBySequenceAsync(conn2, secondEntityName, secondSubscriptionName, secondDeadLetter, secondSequenceNumber, ct);

                var corr1 = ToCorrelationMessage(conn1, firstEntityName, firstSubscriptionName, msg1);
                var corr2 = ToCorrelationMessage(conn2, secondEntityName, secondSubscriptionName, msg2);
                var comparison = _comparisonService.Compare(corr1, corr2);

                return ((object)new
                {
                    ok = true,
                    first = new { connection = conn1.Name, entity = firstEntityName, subscription = firstSubscriptionName, deadLetter = firstDeadLetter, msg1.SequenceNumber, msg1.MessageId },
                    second = new { connection = conn2.Name, entity = secondEntityName, subscription = secondSubscriptionName, deadLetter = secondDeadLetter, msg2.SequenceNumber, msg2.MessageId },
                    bodyDiff = new
                    {
                        comparison.Body.Kind,
                        comparison.Body.IsChanged,
                        firstBody = Truncate(comparison.Body.First, 8192),
                        secondBody = Truncate(comparison.Body.Second, 8192)
                    },
                    timeDelta = comparison.EnqueueTimeDelta,
                    changedFields = comparison.FieldChanges,
                    propertyChanges = comparison.PropertyChanges.Where(p => p.Kind != MessagePropertyChangeKind.Unchanged).ToList()
                }, conn1.Name, (ConnectionEnvironment?)conn1.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "trace_correlation", Title = "Trace Correlation ID Across Entities", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Traces messages sharing a correlationId (or sessionId) across the live desktop correlation catalog (if running) and/or peeks across specified queues/subscriptions (active + dead-letter), returning a chronological timeline.")]
    public Task<string> TraceCorrelationAsync(
        [Description("CorrelationId (or SessionId) to trace.")] string correlationId,
        [Description("Optional list of entity paths to scan ('queueName' or 'topicName/subscriptionName'). If omitted, scans up to 10 entities with messages.")] string[]? entities = null,
        [Description("Include dead-letter subqueues during broker scan (default true).")] bool includeDeadLetter = true,
        [Description("Max messages to scan per subqueue (1-200, default 100).")] int scanPerEntity = 100,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "trace_correlation",
            $"correlationId={correlationId},entities={entities?.Length ?? 0}",
            async () =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
                await _policy.EnsureAccessAllowedAsync(ct);

                var timeline = new List<object>();
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 1. Check live desktop correlation catalog first if available.
                var desktopGroups = await _bridge.TryGetCorrelationGroupsAsync(ct);
                if (desktopGroups != null)
                {
                    foreach (var group in desktopGroups.Where(g =>
                        string.Equals(g.DisplayId, correlationId.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        foreach (var m in group.Messages)
                        {
                            var dedupKey = $"{m.NamespaceName}|{m.EntityName}|{m.SubscriptionName}|{m.SequenceNumber}|{m.MessageId}";
                            if (seenKeys.Add(dedupKey))
                            {
                                timeline.Add(new
                                {
                                    source = "DesktopCorrelationCatalog",
                                    m.NamespaceName,
                                    m.EntityName,
                                    m.SubscriptionName,
                                    m.SequenceNumber,
                                    m.MessageId,
                                    m.CorrelationId,
                                    m.SessionId,
                                    m.Subject,
                                    m.EnqueuedTime,
                                    bodyPreview = Truncate(m.Body, 512)
                                });
                            }
                        }
                    }
                }

                // 2. Broker scan across target entities.
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var clampedScan = Math.Clamp(scanPerEntity, 1, 200);
                var targets = await ResolveScanTargetsAsync(resolved, entities, ct);

                foreach (var (entity, sub, requiresSession) in targets)
                {
                    var subqueues = includeDeadLetter ? new[] { false, true } : new[] { false };
                    foreach (var isDlq in subqueues)
                    {
                        IReadOnlyList<MessageInfo> scanned;
                        try
                        {
                            scanned = await PeekBatchWindowAsync(
                                resolved.Operations,
                                entity,
                                sub,
                                isDlq,
                                requiresSession && !isDlq,
                                sessionId: null,
                                fromSequenceNumber: null,
                                maxToScan: clampedScan,
                                ct);
                        }
                        catch
                        {
                            continue;
                        }

                        foreach (var msg in scanned)
                        {
                            var matches =
                                string.Equals(msg.CorrelationId, correlationId.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(msg.SessionId, correlationId.Trim(), StringComparison.OrdinalIgnoreCase);

                            if (!matches)
                            {
                                continue;
                            }

                            var dedupKey = $"{resolved.Name}|{entity}|{sub}|{isDlq}|{msg.SequenceNumber}|{msg.MessageId}";
                            if (seenKeys.Add(dedupKey))
                            {
                                timeline.Add(new
                                {
                                    source = isDlq ? "BrokerDeadLetter" : "BrokerActive",
                                    namespaceName = resolved.Name,
                                    entityName = entity,
                                    subscriptionName = sub,
                                    deadLetter = isDlq,
                                    msg.SequenceNumber,
                                    msg.MessageId,
                                    msg.CorrelationId,
                                    msg.SessionId,
                                    msg.Subject,
                                    msg.DeliveryCount,
                                    msg.DeadLetterReason,
                                    msg.EnqueuedTime,
                                    bodyPreview = Truncate(msg.Body, 512)
                                });
                            }
                        }
                    }
                }

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    correlationId,
                    scannedEntityCount = targets.Count,
                    matchedCount = timeline.Count,
                    timeline
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "capture_live_messages", Title = "Capture Live Messages (Bounded Peek)", ReadOnly = true, Idempotent = false, OpenWorld = true)]
    [Description("Observes newly arriving messages on a queue or topic subscription using peek-only polling for a bounded duration (1-30s) or until maxMessages (1-50) arrive, without locking or affecting delivery counts.")]
    public Task<string> CaptureLiveMessagesAsync(
        [Description("Queue or topic name.")] string entityName,
        [Description("Optional subscription name for a topic.")] string? subscriptionName = null,
        [Description("Capture window in seconds (1-30, default 10).")] int durationSeconds = 10,
        [Description("Stop early after capturing this many new messages (1-50, default 20).")] int maxMessages = 20,
        [Description("Include messages already present at capture start (default false; captures only newly arriving messages).")] bool includeExistingTail = false,
        [Description("Maximum body chars per message (default 2048).")] int maxBodyChars = 2048,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "capture_live_messages",
            $"entity={entityName},sub={subscriptionName},duration={durationSeconds}s,max={maxMessages}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var clampedDuration = Math.Clamp(durationSeconds, 1, 30);
                var clampedMax = Math.Clamp(maxMessages, 1, 50);

                var requiresSession = await _metadataCache.ResolveRequiresSessionAsync(
                    resolved.Key,
                    resolved.Operations,
                    entityName,
                    subscriptionName,
                    null,
                    ct);

                // Establish high-water mark before capturing.
                long? cursor = null;
                var captured = new List<McpMessageDto>();
                var baseline = (await resolved.Operations.PeekMessagesAsync(
                    entityName, subscriptionName, 50, null, deadLetter: false, requiresSession, null, ct)).ToList();

                if (baseline.Count > 0)
                {
                    cursor = baseline[^1].SequenceNumber + 1;
                    if (includeExistingTail)
                    {
                        foreach (var m in baseline.TakeLast(clampedMax))
                        {
                            captured.Add(McpToolExecutionContext.ToMessageDto(m, maxBodyChars));
                        }
                    }
                }

                using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadlineCts.CancelAfter(TimeSpan.FromSeconds(clampedDuration));

                while (captured.Count < clampedMax && !deadlineCts.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(750), deadlineCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        break;
                    }

                    var remaining = clampedMax - captured.Count;
                    var batch = (await resolved.Operations.PeekMessagesAsync(
                        entityName, subscriptionName, remaining, cursor, deadLetter: false, requiresSession, null, deadlineCts.Token)).ToList();

                    if (batch.Count > 0)
                    {
                        cursor = batch[^1].SequenceNumber + 1;
                        foreach (var m in batch)
                        {
                            captured.Add(McpToolExecutionContext.ToMessageDto(m, maxBodyChars));
                            if (captured.Count >= clampedMax)
                            {
                                break;
                            }
                        }
                    }
                }

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    entityName,
                    subscriptionName,
                    durationSeconds = clampedDuration,
                    capturedCount = captured.Count,
                    nextSequenceNumber = cursor,
                    messages = captured
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    private static async Task<List<MessageInfo>> PeekBatchWindowAsync(
        IServiceBusOperations operations,
        string entityName,
        string? subscriptionName,
        bool deadLetter,
        bool requiresSession,
        string? sessionId,
        long? fromSequenceNumber,
        int maxToScan,
        CancellationToken ct)
    {
        var collected = new List<MessageInfo>();
        var cursor = fromSequenceNumber;

        while (collected.Count < maxToScan)
        {
            var batchSize = Math.Min(100, maxToScan - collected.Count);
            var batch = (await operations.PeekMessagesAsync(
                entityName,
                subscriptionName,
                batchSize,
                cursor,
                deadLetter,
                requiresSession,
                sessionId,
                ct)).ToList();

            if (batch.Count == 0)
            {
                break;
            }

            collected.AddRange(batch);
            var nextSeq = batch[^1].SequenceNumber + 1;
            if (cursor.HasValue && nextSeq <= cursor.Value)
            {
                break;
            }

            cursor = nextSeq;
            if (batch.Count < batchSize)
            {
                break;
            }
        }

        return collected;
    }

    private async Task<MessageInfo> FetchSingleBySequenceAsync(
        ResolvedMcpConnection resolved,
        string entityName,
        string? subscriptionName,
        bool deadLetter,
        long sequenceNumber,
        CancellationToken ct)
    {
        var requiresSession = await _metadataCache.ResolveRequiresSessionAsync(
            resolved.Key, resolved.Operations, entityName, subscriptionName, null, ct);

        var peeked = (await resolved.Operations.PeekMessagesAsync(
            entityName, subscriptionName, 1, sequenceNumber, deadLetter, requiresSession && !deadLetter, null, ct)).ToList();

        var exact = peeked.FirstOrDefault(m => m.SequenceNumber == sequenceNumber);
        if (exact == null)
        {
            throw new McpToolException(
                "MESSAGE_NOT_FOUND",
                $"Message with sequence number {sequenceNumber} was not found in '{entityName}'{(subscriptionName != null ? $"/{subscriptionName}" : "")}{(deadLetter ? " (DLQ)" : "")}.",
                "Verify the sequence number with peek_messages and check whether deadLetter should be true.");
        }

        return exact;
    }

    private static CorrelationMessage ToCorrelationMessage(
        ResolvedMcpConnection conn,
        string entityName,
        string? subscriptionName,
        MessageInfo message)
    {
        var props = new Dictionary<string, object>(message.Properties, StringComparer.Ordinal);
        return new CorrelationMessage(
            CorrelationMessageSource.Loaded,
            conn.Name,
            conn.Environment,
            entityName,
            string.IsNullOrWhiteSpace(subscriptionName) ? "Queue" : "Subscription",
            string.IsNullOrWhiteSpace(subscriptionName) ? null : entityName,
            subscriptionName,
            message.MessageId,
            message.CorrelationId,
            message.SessionId,
            message.ContentType,
            message.Body,
            message.EnqueuedTime,
            message.SequenceNumber,
            props,
            message.Subject,
            message.To,
            message.ReplyTo,
            message.ReplyToSessionId,
            message.PartitionKey,
            message.TimeToLive)
        {
            IsBodyIntact = message.IsBodyIntact
        };
    }

    private static async Task<List<(string Entity, string? Sub, bool RequiresSession)>> ResolveScanTargetsAsync(
        ResolvedMcpConnection resolved,
        string[]? entities,
        CancellationToken ct)
    {
        var targets = new List<(string Entity, string? Sub, bool RequiresSession)>();

        if (entities is { Length: > 0 })
        {
            foreach (var item in entities.Take(15))
            {
                if (string.IsNullOrWhiteSpace(item)) continue;
                var parts = item.Split('/', 2, StringSplitOptions.TrimEntries);
                targets.Add(parts.Length == 2
                    ? (parts[0], parts[1], false)
                    : (parts[0], null, false));
            }
            return targets;
        }

        var queues = (await resolved.Operations.GetQueuesAsync(ct))
            .Where(q => q.ActiveMessageCount > 0 || q.DeadLetterCount > 0)
            .OrderByDescending(q => q.DeadLetterCount + q.ActiveMessageCount)
            .Take(8);

        foreach (var q in queues)
        {
            targets.Add((q.Name, null, q.RequiresSession));
        }

        if (targets.Count < 10)
        {
            var topics = await resolved.Operations.GetTopicsAsync(ct);
            foreach (var topic in topics)
            {
                if (targets.Count >= 10) break;
                var subs = (await resolved.Operations.GetSubscriptionsAsync(topic.Name, ct))
                    .Where(s => s.ActiveMessageCount > 0 || s.DeadLetterCount > 0);
                foreach (var sub in subs)
                {
                    if (targets.Count >= 10) break;
                    targets.Add((topic.Name, sub.Name, sub.RequiresSession));
                }
            }
        }

        return targets;
    }

    private static bool MatchesFilters(
        MessageInfo msg,
        string? bodyContains,
        Regex? bodyRegex,
        string? correlationId,
        string? messageId,
        string? sessionId,
        string? subjectContains,
        string? deadLetterReasonContains,
        string? propertyKey,
        string? propertyValueContains,
        DateTimeOffset? enqueuedAfter,
        DateTimeOffset? enqueuedBefore)
    {
        if (!string.IsNullOrWhiteSpace(bodyContains) &&
            !(msg.Body?.Contains(bodyContains, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }

        if (bodyRegex != null && !bodyRegex.IsMatch(msg.Body ?? string.Empty))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(correlationId) &&
            !(msg.CorrelationId?.Contains(correlationId.Trim(), StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(messageId) &&
            !(msg.MessageId?.Contains(messageId.Trim(), StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(sessionId) &&
            !string.Equals(msg.SessionId, sessionId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(subjectContains) &&
            !(msg.Subject?.Contains(subjectContains, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(deadLetterReasonContains))
        {
            var inReason = msg.DeadLetterReason?.Contains(deadLetterReasonContains, StringComparison.OrdinalIgnoreCase) ?? false;
            var inDesc = msg.DeadLetterErrorDescription?.Contains(deadLetterReasonContains, StringComparison.OrdinalIgnoreCase) ?? false;
            if (!inReason && !inDesc)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(propertyKey))
        {
            var prop = msg.Properties.FirstOrDefault(kvp =>
                string.Equals(kvp.Key, propertyKey.Trim(), StringComparison.OrdinalIgnoreCase));
            if (prop.Key == null)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(propertyValueContains) &&
                !(prop.Value?.ToString()?.Contains(propertyValueContains, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return false;
            }
        }

        if (enqueuedAfter.HasValue && msg.EnqueuedTime < enqueuedAfter.Value)
        {
            return false;
        }

        if (enqueuedBefore.HasValue && msg.EnqueuedTime > enqueuedBefore.Value)
        {
            return false;
        }

        return true;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..maxLength] + "…";
    }
}
