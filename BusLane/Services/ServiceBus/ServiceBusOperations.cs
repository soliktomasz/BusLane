namespace BusLane.Services.ServiceBus;

using System.Text.Json;
using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using BusLane.Models;
using Serilog;

/// <summary>
/// Configuration options for Service Bus batch operations.
/// </summary>
public record ServiceBusOperationOptions
{
    /// <summary>Maximum number of sessions to check when processing session-enabled entities.</summary>
    public int MaxSessionsToCheck { get; init; } = 10;

    /// <summary>Number of messages to process per batch during purge operations.</summary>
    public int PurgeBatchSize { get; init; } = 100;

    /// <summary>Timeout for receiving messages during purge operations.</summary>
    public TimeSpan PurgeReceiveTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Number of messages to process per batch during delete operations.</summary>
    public int DeleteBatchSize { get; init; } = 100;

    /// <summary>Timeout for receiving messages during delete operations.</summary>
    public TimeSpan DeleteReceiveTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Timeout for receiving peek-lock messages.</summary>
    public TimeSpan ReceiveTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Number of consecutive empty batches before stopping an operation.</summary>
    public int MaxEmptyBatches { get; init; } = 3;

    /// <summary>Maximum number of messages scanned while locating selected messages.</summary>
    public int MaxSelectedMessageScanCount { get; init; } = 1000;

    /// <summary>Number of messages to send per batch during resend operations.</summary>
    public int ResendBatchSize { get; init; } = 50;

    /// <summary>Default TTL for queues/topics when not specified by the service.</summary>
    public TimeSpan DefaultMessageTimeToLive { get; init; } = TimeSpan.FromDays(14);

    /// <summary>Default lock duration when not specified by the service.</summary>
    public TimeSpan DefaultLockDuration { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Default options instance with standard values.</summary>
    public static ServiceBusOperationOptions Default { get; } = new();
}

/// <summary>
/// Shared operations and utilities for Service Bus services.
/// Used by ConnectionStringOperations and AzureCredentialOperations implementations.
/// </summary>
internal static class ServiceBusOperations
{
    // Default options used by shared operations.
    public static ServiceBusOperationOptions Options { get; } = ServiceBusOperationOptions.Default;

    // Convenience accessors for backwards compatibility
    public static int MaxSessionsToCheck => Options.MaxSessionsToCheck;
    public static int PurgeBatchSize => Options.PurgeBatchSize;
    public static TimeSpan PurgeReceiveTimeout => Options.PurgeReceiveTimeout;
    public static int DeleteBatchSize => Options.DeleteBatchSize;
    public static TimeSpan DeleteReceiveTimeout => Options.DeleteReceiveTimeout;
    public static TimeSpan ReceiveTimeout => Options.ReceiveTimeout;
    public static int MaxEmptyBatches => Options.MaxEmptyBatches;
    public static int MaxSelectedMessageScanCount => Options.MaxSelectedMessageScanCount;
    public static int ResendBatchSize => Options.ResendBatchSize;

    internal static readonly TimeSpan SessionAcceptTimeout = TimeSpan.FromSeconds(5);
    // Short, because every session pays this wait once. A session left early is offered again by the broker.
    private static readonly TimeSpan SessionPurgeReceiveTimeout = TimeSpan.FromSeconds(1);
    internal static readonly int SessionInspectorPeekBatchSize = 100;

    internal record SessionMessageSnapshot(
        string SessionId,
        long MessageCount,
        DateTimeOffset? LastActivityAt,
        DateTimeOffset? LockedUntil,
        string? State);

    /// <summary>
    /// Builds Azure SDK queue creation options from BusLane creation options.
    /// </summary>
    public static CreateQueueOptions BuildCreateQueueOptions(QueueCreationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Name))
        {
            throw new ArgumentException("Queue name is required.", nameof(QueueCreationOptions.Name));
        }

        var sdkOptions = new CreateQueueOptions(options.Name)
        {
            RequiresSession = options.RequiresSession
        };
        if (options.DefaultMessageTimeToLive.HasValue)
        {
            sdkOptions.DefaultMessageTimeToLive = options.DefaultMessageTimeToLive.Value;
        }

        if (options.LockDuration.HasValue)
        {
            sdkOptions.LockDuration = options.LockDuration.Value;
        }

        if (options.DuplicateDetectionHistoryTimeWindow.HasValue)
        {
            sdkOptions.RequiresDuplicateDetection = true;
            sdkOptions.DuplicateDetectionHistoryTimeWindow = options.DuplicateDetectionHistoryTimeWindow.Value;
        }

        if (options.MaxSizeInMegabytes.HasValue)
        {
            sdkOptions.MaxSizeInMegabytes = options.MaxSizeInMegabytes.Value;
        }

        if (options.EnablePartitioning.HasValue)
        {
            sdkOptions.EnablePartitioning = options.EnablePartitioning.Value;
        }

        if (options.EnableBatchedOperations.HasValue)
        {
            sdkOptions.EnableBatchedOperations = options.EnableBatchedOperations.Value;
        }

        if (options.MaxDeliveryCount.HasValue)
        {
            sdkOptions.MaxDeliveryCount = options.MaxDeliveryCount.Value;
        }

        if (options.DeadLetteringOnMessageExpiration.HasValue)
        {
            sdkOptions.DeadLetteringOnMessageExpiration = options.DeadLetteringOnMessageExpiration.Value;
        }

        return sdkOptions;
    }

    /// <summary>
    /// Builds Azure SDK topic creation options from BusLane creation options.
    /// </summary>
    public static CreateTopicOptions BuildCreateTopicOptions(TopicCreationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Name))
        {
            throw new ArgumentException("Topic name is required.", nameof(TopicCreationOptions.Name));
        }

        var sdkOptions = new CreateTopicOptions(options.Name);
        if (options.DefaultMessageTimeToLive.HasValue)
        {
            sdkOptions.DefaultMessageTimeToLive = options.DefaultMessageTimeToLive.Value;
        }

        if (options.DuplicateDetectionHistoryTimeWindow.HasValue)
        {
            sdkOptions.RequiresDuplicateDetection = true;
            sdkOptions.DuplicateDetectionHistoryTimeWindow = options.DuplicateDetectionHistoryTimeWindow.Value;
        }

        if (options.MaxSizeInMegabytes.HasValue)
        {
            sdkOptions.MaxSizeInMegabytes = options.MaxSizeInMegabytes.Value;
        }

        if (options.EnablePartitioning.HasValue)
        {
            sdkOptions.EnablePartitioning = options.EnablePartitioning.Value;
        }

        if (options.EnableBatchedOperations.HasValue)
        {
            sdkOptions.EnableBatchedOperations = options.EnableBatchedOperations.Value;
        }

        return sdkOptions;
    }

    /// <summary>
    /// Builds Azure SDK subscription creation options from BusLane creation options.
    /// </summary>
    public static CreateSubscriptionOptions BuildCreateSubscriptionOptions(
        string topicName,
        SubscriptionCreationOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Name))
        {
            throw new ArgumentException("Subscription name is required.", nameof(SubscriptionCreationOptions.Name));
        }

        return new CreateSubscriptionOptions(topicName, options.Name)
        {
            RequiresSession = options.RequiresSession
        };
    }

    /// <summary>
    /// Maps Azure SDK rule properties into the display model used by BusLane.
    /// </summary>
    public static SubscriptionRuleInfo MapToSubscriptionRuleInfo(RuleProperties rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var actionExpression = rule.Action is SqlRuleAction sqlAction
            ? sqlAction.SqlExpression
            : null;

        return rule.Filter switch
        {
            TrueRuleFilter => new SubscriptionRuleInfo(
                rule.Name,
                SubscriptionRuleFilterType.True,
                "True",
                ActionExpression: actionExpression),

            SqlRuleFilter sqlFilter => new SubscriptionRuleInfo(
                rule.Name,
                SubscriptionRuleFilterType.Sql,
                sqlFilter.SqlExpression,
                sqlFilter.SqlExpression,
                actionExpression),

            CorrelationRuleFilter correlationFilter => BuildCorrelationRuleInfo(rule.Name, correlationFilter, actionExpression),

            _ => new SubscriptionRuleInfo(
                rule.Name,
                SubscriptionRuleFilterType.Sql,
                rule.Filter.ToString() ?? string.Empty,
                ActionExpression: actionExpression)
        };
    }

    /// <summary>
    /// Builds Azure SDK rule creation options from BusLane creation options.
    /// </summary>
    public static CreateRuleOptions BuildCreateRuleOptions(SubscriptionRuleCreationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Name))
        {
            throw new ArgumentException("Rule name is required.", nameof(SubscriptionRuleCreationOptions.Name));
        }

        RuleFilter filter = options.FilterType switch
        {
            SubscriptionRuleFilterType.True => new TrueRuleFilter(),
            SubscriptionRuleFilterType.Sql => BuildSqlRuleFilter(options),
            SubscriptionRuleFilterType.Correlation => BuildCorrelationRuleFilter(options),
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.FilterType, "Unsupported subscription rule filter type.")
        };

        var ruleOptions = new CreateRuleOptions(options.Name, filter);
        if (!string.IsNullOrWhiteSpace(options.ActionExpression))
        {
            ruleOptions.Action = new SqlRuleAction(options.ActionExpression);
        }

        return ruleOptions;
    }

    /// <summary>
    /// Maps a ServiceBusReceivedMessage to our MessageInfo model.
    /// </summary>
    public static MessageInfo MapToMessageInfo(ServiceBusReceivedMessage m) => new(
        m.MessageId,
        m.CorrelationId,
        m.ContentType,
        GetBodyText(m),
        m.EnqueuedTime,
        m.ScheduledEnqueueTime == default ? null : m.ScheduledEnqueueTime,
        m.SequenceNumber,
        m.DeliveryCount,
        m.SessionId,
        m.ApplicationProperties.ToDictionary(k => k.Key, v => v.Value),
        m.Subject,
        m.To,
        m.ReplyTo,
        m.ReplyToSessionId,
        m.PartitionKey,
        m.TimeToLive,
        m.ExpiresAt,
        m.LockToken,
        m.LockedUntil,
        m.DeadLetterSource,
        m.DeadLetterReason,
        m.DeadLetterErrorDescription
    )
    {
        RawBody = IsDataBody(m) ? m.Body : null,
        NonDataBody = IsDataBody(m) ? null : m.GetRawAmqpMessage().Body
    };

    /// <summary>
    /// Gets the body as text. JMS and other AMQP clients can send a value or sequence body,
    /// for which the SDK's Body property throws.
    /// </summary>
    public static string GetBodyText(ServiceBusReceivedMessage message)
    {
        if (IsDataBody(message))
        {
            return message.Body.ToString();
        }

        var body = message.GetRawAmqpMessage().Body;
        if (!body.TryGetValue(out var content))
        {
            body.TryGetSequence(out var sequence);
            content = sequence;
        }

        if (content is null or string)
        {
            return content as string ?? string.Empty;
        }

        try
        {
            return JsonSerializer.Serialize(content);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException)
        {
            return content.ToString() ?? string.Empty;
        }
    }

    private static bool IsDataBody(ServiceBusReceivedMessage message) =>
        message.GetRawAmqpMessage().Body.BodyType == AmqpMessageBodyType.Data;

    public static SessionInspectorItem BuildSessionInspectorItem(
        SessionMessageSnapshot? activeSnapshot,
        SessionMessageSnapshot? deadLetterSnapshot)
    {
        var sessionId = activeSnapshot?.SessionId ?? deadLetterSnapshot?.SessionId;
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var lastActivity = MaxDate(activeSnapshot?.LastActivityAt, deadLetterSnapshot?.LastActivityAt);
        var lockedUntil = MaxDate(activeSnapshot?.LockedUntil, deadLetterSnapshot?.LockedUntil);
        var state = activeSnapshot?.State ?? deadLetterSnapshot?.State;

        return new SessionInspectorItem(
            sessionId,
            activeSnapshot?.MessageCount ?? 0,
            deadLetterSnapshot?.MessageCount ?? 0,
            lastActivity,
            lockedUntil,
            state);
    }

    /// <summary>
    /// Applies message properties to a ServiceBusMessage.
    /// </summary>
    public static void ApplyMessageProperties(
        ServiceBusMessage msg,
        string? contentType,
        string? correlationId,
        string? messageId,
        string? sessionId,
        string? subject,
        string? to,
        string? replyTo,
        string? replyToSessionId,
        string? partitionKey,
        TimeSpan? timeToLive,
        DateTimeOffset? scheduledEnqueueTime,
        IDictionary<string, object>? properties)
    {
        if (!string.IsNullOrWhiteSpace(contentType)) msg.ContentType = contentType;
        if (!string.IsNullOrWhiteSpace(correlationId)) msg.CorrelationId = correlationId;
        if (!string.IsNullOrWhiteSpace(messageId)) msg.MessageId = messageId;
        if (!string.IsNullOrWhiteSpace(sessionId)) msg.SessionId = sessionId;
        if (!string.IsNullOrWhiteSpace(subject)) msg.Subject = subject;
        if (!string.IsNullOrWhiteSpace(to)) msg.To = to;
        if (!string.IsNullOrWhiteSpace(replyTo)) msg.ReplyTo = replyTo;
        if (!string.IsNullOrWhiteSpace(replyToSessionId)) msg.ReplyToSessionId = replyToSessionId;
        if (!string.IsNullOrWhiteSpace(partitionKey)) msg.PartitionKey = partitionKey;
        if (timeToLive.HasValue) msg.TimeToLive = timeToLive.Value;
        if (scheduledEnqueueTime.HasValue) msg.ScheduledEnqueueTime = scheduledEnqueueTime.Value;

        if (properties == null) return;
        foreach (var (key, value) in properties)
            msg.ApplicationProperties[key] = value;
    }

    /// <summary>
    /// Creates a ServiceBusReceiver with the specified options.
    /// </summary>
    public static ServiceBusReceiver CreateReceiver(
        ServiceBusClient client, 
        string entityName, 
        string? subscription, 
        bool deadLetter)
    {
        var options = new ServiceBusReceiverOptions();
        if (deadLetter) 
            options.SubQueue = SubQueue.DeadLetter;

        return subscription != null
            ? client.CreateReceiver(entityName, subscription, options)
            : client.CreateReceiver(entityName, options);
    }

    public static async Task<IReadOnlyList<ReceivedMessageInfo>> ReceiveMessagesAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        int count,
        bool deadLetter,
        bool requiresSession,
        string? sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        if (count <= 0)
        {
            return [];
        }

        // Azure Service Bus does not allow session receivers against subqueues.
        if (requiresSession && !deadLetter)
        {
            var sessionReceiver = string.IsNullOrWhiteSpace(sessionId)
                ? await AcceptNextSessionReceiverAsync(client, entityName, subscription, ct)
                : await AcceptSessionReceiverAsync(client, entityName, subscription, sessionId, ct);

            try
            {
                var sessionMessages = await sessionReceiver.ReceiveMessagesAsync(
                    count,
                    maxWaitTime: ReceiveTimeout,
                    cancellationToken: ct);
                if (sessionMessages.Count == 0)
                {
                    await sessionReceiver.DisposeAsync();
                    return [];
                }

                var lease = new SessionReceiverLease(sessionReceiver, sessionMessages.Count);
                return sessionMessages
                    .Select(message => ToReceivedMessageInfo(message, entityName, subscription, deadLetter, requiresSession, sessionReceiver.SessionId, lease))
                    .ToList();
            }
            catch
            {
                await sessionReceiver.DisposeAsync();
                throw;
            }
        }

        await using var receiver = CreateReceiver(client, entityName, subscription, deadLetter);
        var messages = deadLetter && !string.IsNullOrWhiteSpace(sessionId)
            ? await ReceiveDeadLettersOfSessionAsync(receiver, sessionId, count, ct)
            : await receiver.ReceiveMessagesAsync(
                count,
                maxWaitTime: ReceiveTimeout,
                cancellationToken: ct);

        return messages
            .Select(message => ToReceivedMessageInfo(message, entityName, subscription, deadLetter, requiresSession, null))
            .ToList();
    }

    private static async Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveDeadLettersOfSessionAsync(
        ServiceBusReceiver receiver,
        string sessionId,
        int count,
        CancellationToken ct)
    {
        var found = new List<ServiceBusReceivedMessage>();
        // Stay locked until the scan ends, or the broker would hand out the same messages again
        var others = new List<ServiceBusReceivedMessage>();
        try
        {
            while (found.Count < count && found.Count + others.Count < MaxSelectedMessageScanCount)
            {
                var batch = await receiver.ReceiveMessagesAsync(
                    DeleteBatchSize,
                    found.Count + others.Count == 0 ? ReceiveTimeout : DeleteReceiveTimeout,
                    ct);
                if (batch.Count == 0)
                {
                    break;
                }

                foreach (var message in batch)
                {
                    var isWanted = found.Count < count && string.Equals(message.SessionId, sessionId, StringComparison.Ordinal);
                    (isWanted ? found : others).Add(message);
                }
            }
        }
        finally
        {
            await ReleaseMessagesAsync(receiver, others);
        }

        return found;
    }

    private static async Task ReleaseMessagesAsync(ServiceBusReceiver receiver, List<ServiceBusReceivedMessage> messages)
    {
        foreach (var message in messages)
        {
            try
            {
                await receiver.AbandonMessageAsync(message, cancellationToken: CancellationToken.None);
            }
            catch (ServiceBusException ex)
            {
                Log.Debug(ex, "Failed to release held message {SequenceNumber}", message.SequenceNumber);
            }
        }

        messages.Clear();
    }

    public static async Task<IReadOnlyList<ReceivedMessageInfo>> ReceiveDeferredMessagesAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        IEnumerable<long> sequenceNumbers,
        bool requiresSession,
        string? sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        var sequenceList = sequenceNumbers.Distinct().ToList();
        if (sequenceList.Count == 0)
        {
            return [];
        }

        if (requiresSession)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            var sessionReceiver = await AcceptSessionReceiverAsync(client, entityName, subscription, sessionId, ct);
            try
            {
                var deferredSessionMessages = await sessionReceiver.ReceiveDeferredMessagesAsync(sequenceList, ct);
                if (deferredSessionMessages.Count == 0)
                {
                    await sessionReceiver.DisposeAsync();
                    return [];
                }

                var lease = new SessionReceiverLease(sessionReceiver, deferredSessionMessages.Count);
                return deferredSessionMessages
                    .Select(message => ToReceivedMessageInfo(message, entityName, subscription, deadLetter: false, requiresSession, sessionId, lease))
                    .ToList();
            }
            catch
            {
                await sessionReceiver.DisposeAsync();
                throw;
            }
        }

        await using var receiver = CreateReceiver(client, entityName, subscription, deadLetter: false);
        var deferredMessages = await receiver.ReceiveDeferredMessagesAsync(sequenceList, ct);
        return deferredMessages
            .Select(message => ToReceivedMessageInfo(message, entityName, subscription, deadLetter: false, requiresSession, null))
            .ToList();
    }

    public static async Task CompleteMessageAsync(ServiceBusClient client, ReceivedMessageInfo message, CancellationToken ct)
    {
        await SettleMessageAsync(client, message, receiver => receiver.CompleteMessageAsync(message.ReceivedMessage, ct), ct);
    }

    public static async Task AbandonMessageAsync(ServiceBusClient client, ReceivedMessageInfo message, CancellationToken ct)
    {
        await SettleMessageAsync(client, message, receiver => receiver.AbandonMessageAsync(message.ReceivedMessage, cancellationToken: ct), ct);
    }

    public static async Task DeadLetterMessageAsync(
        ServiceBusClient client,
        ReceivedMessageInfo message,
        string? reason,
        string? description,
        CancellationToken ct)
    {
        await SettleMessageAsync(client, message, receiver => receiver.DeadLetterMessageAsync(message.ReceivedMessage, reason, description, ct), ct);
    }

    public static async Task DeferMessageAsync(ServiceBusClient client, ReceivedMessageInfo message, CancellationToken ct)
    {
        await SettleMessageAsync(client, message, receiver => receiver.DeferMessageAsync(message.ReceivedMessage, cancellationToken: ct), ct);
    }

    public static async Task<DateTimeOffset> RenewMessageLockAsync(ServiceBusClient client, ReceivedMessageInfo message, CancellationToken ct)
    {
        if (message.SessionReceiverLease != null)
        {
            await message.SessionReceiverLease.Receiver.RenewMessageLockAsync(message.ReceivedMessage, ct);
            return message.ReceivedMessage.LockedUntil;
        }

        await using var receiver = await CreateSettlementReceiverAsync(client, message, ct);
        await receiver.RenewMessageLockAsync(message.ReceivedMessage, ct);
        return message.ReceivedMessage.LockedUntil;
    }

    public static ReceivedMessageInfo ToReceivedMessageInfo(
        ServiceBusReceivedMessage message,
        string entityName,
        string? subscription,
        bool deadLetter,
        bool requiresSession,
        string? sessionId,
        SessionReceiverLease? sessionReceiverLease = null) =>
        new(MapToMessageInfo(message), message, entityName, subscription, deadLetter, requiresSession, sessionId)
        {
            SessionReceiverLease = sessionReceiverLease
        };

    private static async Task SettleMessageAsync(
        ServiceBusClient client,
        ReceivedMessageInfo message,
        Func<ServiceBusReceiver, Task> settle,
        CancellationToken ct)
    {
        if (message.SessionReceiverLease != null)
        {
            await settle(message.SessionReceiverLease.Receiver);
            await message.SessionReceiverLease.ReleaseSettlementAsync();
            return;
        }

        await using var receiver = await CreateSettlementReceiverAsync(client, message, ct);
        await settle(receiver);
    }

    private static async Task<ServiceBusReceiver> CreateSettlementReceiverAsync(
        ServiceBusClient client,
        ReceivedMessageInfo message,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(message);
        if (message.RequiresSession && !message.DeadLetter)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(message.SessionId);
            return await AcceptSessionReceiverAsync(
                client,
                message.EntityName,
                message.SubscriptionName,
                message.SessionId,
                ct);
        }

        return CreateReceiver(client, message.EntityName, message.SubscriptionName, message.DeadLetter);
    }

    /// <summary>
    /// Peeks messages from a standard (non-session) entity.
    /// </summary>
    public static async Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekStandardMessagesAsync(
        ServiceBusClient client, 
        string entityName, 
        string? subscription,
        int count, 
        long? fromSequenceNumber,
        bool deadLetter, 
        CancellationToken ct)
    {
        await using var receiver = CreateReceiver(client, entityName, subscription, deadLetter);

        var allMessages = new List<ServiceBusReceivedMessage>(count);
        var nextFromSequenceNumber = fromSequenceNumber;

        while (allMessages.Count < count)
        {
            var remaining = count - allMessages.Count;
            var batch = nextFromSequenceNumber.HasValue
                ? await receiver.PeekMessagesAsync(remaining, nextFromSequenceNumber.Value, cancellationToken: ct)
                : await receiver.PeekMessagesAsync(remaining, cancellationToken: ct);

            if (batch.Count == 0)
            {
                break;
            }

            allMessages.AddRange(batch);

            var lastSequenceNumber = batch[^1].SequenceNumber;
            if (lastSequenceNumber == long.MaxValue)
            {
                break;
            }

            nextFromSequenceNumber = lastSequenceNumber + 1;
        }

        return allMessages;
    }

    /// <summary>
    /// Peeks messages from a session-enabled entity.
    /// </summary>
    public static async Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekSessionMessagesAsync(
        ServiceBusClient client, 
        string entityName, 
        string? subscription,
        int count,
        long? fromSequenceNumber,
        bool deadLetter, 
        CancellationToken ct)
    {
        // Azure Service Bus does not allow session receivers against subqueues.
        if (deadLetter)
        {
            return await PeekStandardMessagesAsync(client, entityName, subscription, count, fromSequenceNumber, deadLetter, ct);
        }

        var allMessages = new List<ServiceBusReceivedMessage>();
        var sessionsChecked = new HashSet<string>();
        var acquiredSessionReceivers = new List<ServiceBusSessionReceiver>();

        try
        {
            while (allMessages.Count < count && sessionsChecked.Count < Math.Max(MaxSessionsToCheck, count))
            {
                try
                {
                    using var acceptTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    acceptTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                    var sessionReceiver = await AcceptNextSessionReceiverAsync(
                        client, entityName, subscription, acceptTimeoutCts.Token);

                    if (sessionsChecked.Contains(sessionReceiver.SessionId))
                    {
                        await sessionReceiver.DisposeAsync();
                        break;
                    }

                    sessionsChecked.Add(sessionReceiver.SessionId);
                    acquiredSessionReceivers.Add(sessionReceiver);

                    var remaining = count - allMessages.Count;
                    var sessionMessages = fromSequenceNumber.HasValue
                        ? await sessionReceiver.PeekMessagesAsync(remaining, fromSequenceNumber.Value, cancellationToken: ct)
                        : await sessionReceiver.PeekMessagesAsync(remaining, cancellationToken: ct);
                    allMessages.AddRange(sessionMessages);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.ServiceTimeout)
                {
                    break;
                }
            }
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.ServiceTimeout)
        {
            // No sessions available at all
        }
        finally
        {
            foreach (var receiver in acquiredSessionReceivers)
            {
                try
                {
                    await receiver.DisposeAsync();
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }

        return allMessages;
    }

    public static async Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekSessionMessagesAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        string sessionId,
        int count,
        long? fromSequenceNumber,
        bool deadLetter,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        // Azure Service Bus does not allow session receivers against subqueues.
        if (deadLetter)
        {
            var messages = await PeekStandardMessagesAsync(client, entityName, subscription, count, fromSequenceNumber, deadLetter, ct);
            return messages.Where(m => string.Equals(m.SessionId, sessionId, StringComparison.Ordinal)).ToList();
        }

        await using var receiver = await AcceptSessionReceiverAsync(client, entityName, subscription, sessionId, ct);

        var allMessages = new List<ServiceBusReceivedMessage>(count);
        var nextFromSequenceNumber = fromSequenceNumber;

        while (allMessages.Count < count)
        {
            var remaining = count - allMessages.Count;
            var batch = nextFromSequenceNumber.HasValue
                ? await receiver.PeekMessagesAsync(remaining, nextFromSequenceNumber.Value, cancellationToken: ct)
                : await receiver.PeekMessagesAsync(remaining, cancellationToken: ct);

            if (batch.Count == 0)
            {
                break;
            }

            allMessages.AddRange(batch);

            var lastSequenceNumber = batch[^1].SequenceNumber;
            if (lastSequenceNumber == long.MaxValue)
            {
                break;
            }

            nextFromSequenceNumber = lastSequenceNumber + 1;
        }

        return allMessages;
    }

    public static async Task<IReadOnlyList<SessionInspectorItem>> GetSessionInspectorItemsAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        CancellationToken ct)
    {
        var maxSessions = Math.Max(MaxSessionsToCheck, 25);
        var activeSessions = await DiscoverSessionIdsAsync(client, entityName, subscription, maxSessions, ct);
        var deadLetterSnapshots = await GetDeadLetterSnapshotsAsync(client, entityName, subscription, ct);
        var deadLetterSessions = deadLetterSnapshots.Values
            .OrderByDescending(static snapshot => snapshot.LastActivityAt)
            .Take(maxSessions)
            .Select(static snapshot => snapshot.SessionId);
        var allSessionIds = activeSessions.Concat(deadLetterSessions).Distinct(StringComparer.Ordinal).ToList();

        var items = new List<SessionInspectorItem>(allSessionIds.Count);
        foreach (var sessionId in allSessionIds)
        {
            ct.ThrowIfCancellationRequested();

            var activeSnapshot = await GetSessionSnapshotAsync(client, entityName, subscription, sessionId, ct);
            var deadLetterSnapshot = deadLetterSnapshots.GetValueOrDefault(sessionId);

            if (activeSnapshot == null && deadLetterSnapshot == null)
            {
                Log.Debug("Skipping session {SessionId} because it was drained before snapshotting completed", sessionId);
                continue;
            }

            items.Add(BuildSessionInspectorItem(activeSnapshot, deadLetterSnapshot));
        }

        return items
            .OrderByDescending(static session => session.LastActivityAt ?? DateTimeOffset.MinValue)
            .ThenBy(static session => session.SessionId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Accepts the next available session receiver.
    /// </summary>
    public static async Task<ServiceBusSessionReceiver> AcceptNextSessionReceiverAsync(
        ServiceBusClient client, 
        string entityName, 
        string? subscription,
        CancellationToken ct)
    {
        var sessionOptions = new ServiceBusSessionReceiverOptions { ReceiveMode = ServiceBusReceiveMode.PeekLock };

        return subscription != null
            ? await client.AcceptNextSessionAsync(entityName, subscription, sessionOptions, ct)
            : await client.AcceptNextSessionAsync(entityName, sessionOptions, ct);
    }

    public static async Task<ServiceBusSessionReceiver> AcceptSessionReceiverAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        string sessionId,
        CancellationToken ct)
    {
        var sessionOptions = new ServiceBusSessionReceiverOptions { ReceiveMode = ServiceBusReceiveMode.PeekLock };

        return subscription != null
            ? await client.AcceptSessionAsync(entityName, subscription, sessionId, sessionOptions, ct)
            : await client.AcceptSessionAsync(entityName, sessionId, sessionOptions, ct);
    }

    /// <summary>Accepts the next session, or returns null when no unlocked session has messages.</summary>
    private static async Task<ServiceBusSessionReceiver?> TryAcceptNextSessionAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        CancellationToken ct)
    {
        using var acceptTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        acceptTimeoutCts.CancelAfter(SessionAcceptTimeout);
        try
        {
            return await AcceptNextSessionReceiverAsync(client, entityName, subscription, acceptTimeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ServiceBusException ex) when (ex.Reason is ServiceBusFailureReason.ServiceTimeout or ServiceBusFailureReason.SessionCannotBeLocked)
        {
            return null;
        }
    }

    private static async Task<HashSet<string>> DiscoverSessionIdsAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        int maxSessions,
        CancellationToken ct)
    {
        var sessionIds = new HashSet<string>(StringComparer.Ordinal);
        var acquiredReceivers = new List<ServiceBusSessionReceiver>();

        try
        {
            while (sessionIds.Count < maxSessions &&
                   await TryAcceptNextSessionAsync(client, entityName, subscription, ct) is { } receiver)
            {
                if (!sessionIds.Add(receiver.SessionId))
                {
                    await receiver.DisposeAsync();
                    break;
                }

                acquiredReceivers.Add(receiver);
            }
        }
        finally
        {
            foreach (var receiver in acquiredReceivers)
            {
                try
                {
                    await receiver.DisposeAsync();
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }

        return sessionIds;
    }

    /// <summary>Groups dead letters by session with plain peeks; subqueues do not support session receivers.</summary>
    private static async Task<Dictionary<string, SessionMessageSnapshot>> GetDeadLetterSnapshotsAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        CancellationToken ct)
    {
        var snapshots = new Dictionary<string, SessionMessageSnapshot>(StringComparer.Ordinal);
        await using var receiver = CreateReceiver(client, entityName, subscription, deadLetter: true);

        var fromSequenceNumber = 0L;
        while (true)
        {
            var batch = await receiver.PeekMessagesAsync(SessionInspectorPeekBatchSize, fromSequenceNumber, ct);
            foreach (var message in batch.Where(static message => !string.IsNullOrWhiteSpace(message.SessionId)))
            {
                var existing = snapshots.GetValueOrDefault(message.SessionId);
                snapshots[message.SessionId] = new SessionMessageSnapshot(
                    message.SessionId,
                    (existing?.MessageCount ?? 0) + 1,
                    MaxDate(existing?.LastActivityAt, message.EnqueuedTime),
                    LockedUntil: null,
                    State: null);
            }

            if (batch.Count == 0 || batch[^1].SequenceNumber == long.MaxValue)
            {
                return snapshots;
            }

            fromSequenceNumber = batch[^1].SequenceNumber + 1;
        }
    }

    private static async Task<SessionMessageSnapshot?> GetSessionSnapshotAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        string sessionId,
        CancellationToken ct)
    {
        try
        {
            using var acceptTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            acceptTimeoutCts.CancelAfter(SessionAcceptTimeout);

            await using var receiver = await AcceptSessionReceiverAsync(
                client,
                entityName,
                subscription,
                sessionId,
                acceptTimeoutCts.Token);

            var state = await receiver.GetSessionStateAsync(ct);
            var count = 0L;
            DateTimeOffset? lastActivity = null;
            long? nextFromSequenceNumber = null;

            while (true)
            {
                var batch = nextFromSequenceNumber.HasValue
                    ? await receiver.PeekMessagesAsync(SessionInspectorPeekBatchSize, nextFromSequenceNumber.Value, cancellationToken: ct)
                    : await receiver.PeekMessagesAsync(SessionInspectorPeekBatchSize, cancellationToken: ct);

                if (batch.Count == 0)
                {
                    break;
                }

                count += batch.Count;
                var batchLastActivity = batch.Max(static message => message.EnqueuedTime);
                lastActivity = MaxDate(lastActivity, batchLastActivity);

                var lastSequenceNumber = batch[^1].SequenceNumber;
                if (lastSequenceNumber == long.MaxValue)
                {
                    break;
                }

                nextFromSequenceNumber = lastSequenceNumber + 1;
            }

            return new SessionMessageSnapshot(
                sessionId,
                count,
                lastActivity,
                receiver.SessionLockedUntil,
                FormatSessionState(state));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ServiceBusException ex) when (ex.Reason is ServiceBusFailureReason.ServiceTimeout or ServiceBusFailureReason.SessionCannotBeLocked)
        {
            return null;
        }
    }

    private static string? FormatSessionState(BinaryData? state)
    {
        if (state == null || state.ToMemory().IsEmpty)
        {
            return null;
        }

        try
        {
            return state.ToString();
        }
        catch
        {
            return Convert.ToBase64String(state.ToArray());
        }
    }

    private static DateTimeOffset? MaxDate(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (!left.HasValue)
        {
            return right;
        }

        if (!right.HasValue)
        {
            return left;
        }

        return left.Value >= right.Value ? left : right;
    }

    private static SubscriptionRuleInfo BuildCorrelationRuleInfo(
        string ruleName,
        CorrelationRuleFilter filter,
        string? actionExpression)
    {
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        AddIfPresent(properties, nameof(filter.CorrelationId), filter.CorrelationId);
        AddIfPresent(properties, nameof(filter.MessageId), filter.MessageId);
        AddIfPresent(properties, nameof(filter.To), filter.To);
        AddIfPresent(properties, nameof(filter.ReplyTo), filter.ReplyTo);
        AddIfPresent(properties, nameof(filter.Subject), filter.Subject);
        AddIfPresent(properties, nameof(filter.SessionId), filter.SessionId);
        AddIfPresent(properties, nameof(filter.ReplyToSessionId), filter.ReplyToSessionId);
        AddIfPresent(properties, nameof(filter.ContentType), filter.ContentType);

        foreach (var property in filter.ApplicationProperties)
        {
            if (property.Value != null)
            {
                properties.TryAdd(property.Key, property.Value.ToString() ?? string.Empty);
            }
        }

        var display = properties.Count == 0
            ? "Correlation"
            : string.Join(", ", properties.Select(static p => $"{p.Key} = {p.Value}"));

        return new SubscriptionRuleInfo(
            ruleName,
            SubscriptionRuleFilterType.Correlation,
            display,
            ActionExpression: actionExpression,
            CorrelationProperties: properties,
            TypedCorrelationProperties: filter.ApplicationProperties
                .Where(static property => property.Value != null)
                .ToDictionary(static property => property.Key, static property => ScheduledMessagePropertyValue.FromObject(property.Value)));
    }

    private static SqlRuleFilter BuildSqlRuleFilter(SubscriptionRuleCreationOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SqlExpression))
        {
            throw new ArgumentException("SQL expression is required.", nameof(SubscriptionRuleCreationOptions.SqlExpression));
        }

        return new SqlRuleFilter(options.SqlExpression);
    }

    private static CorrelationRuleFilter BuildCorrelationRuleFilter(SubscriptionRuleCreationOptions options)
    {
        if (options.CorrelationProperties == null || options.CorrelationProperties.Count == 0)
        {
            throw new ArgumentException("At least one correlation property is required.", nameof(SubscriptionRuleCreationOptions.CorrelationProperties));
        }

        var filter = new CorrelationRuleFilter();
        foreach (var (key, value) in options.CorrelationProperties)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            switch (key)
            {
                case nameof(CorrelationRuleFilter.CorrelationId):
                    filter.CorrelationId = value;
                    break;
                case nameof(CorrelationRuleFilter.MessageId):
                    filter.MessageId = value;
                    break;
                case nameof(CorrelationRuleFilter.To):
                    filter.To = value;
                    break;
                case nameof(CorrelationRuleFilter.ReplyTo):
                    filter.ReplyTo = value;
                    break;
                case nameof(CorrelationRuleFilter.Subject):
                    filter.Subject = value;
                    break;
                case nameof(CorrelationRuleFilter.SessionId):
                    filter.SessionId = value;
                    break;
                case nameof(CorrelationRuleFilter.ReplyToSessionId):
                    filter.ReplyToSessionId = value;
                    break;
                case nameof(CorrelationRuleFilter.ContentType):
                    filter.ContentType = value;
                    break;
                default:
                    // The string form would never match a message whose property is a number or boolean.
                    filter.ApplicationProperties[key] =
                        options.TypedCorrelationProperties?.GetValueOrDefault(key)?.ToObject() ?? value;
                    break;
            }
        }

        return filter;
    }

    private static void AddIfPresent(IDictionary<string, string> properties, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            properties[key] = value;
        }
    }

    public static async Task<BulkOperationExecutionResult> DeleteMessagesDetailedAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        IEnumerable<MessageIdentifier> messages,
        bool deadLetter,
        IProgress<BulkOperationProgress>? progress = null,
        bool requiresSession = false,
        CancellationToken ct = default)
    {
        var requestedMessages = messages.ToList();
        var succeeded = new HashSet<MessageIdentifier>();
        var failureExceptions = new Dictionary<MessageIdentifier, ServiceBusException>();
        var explicitFailures = new Dictionary<MessageIdentifier, BulkOperationFailure>();

        // Azure Service Bus does not allow session receivers against subqueues.
        if (requiresSession && !deadLetter)
        {
            foreach (var identifier in requestedMessages.Where(message => string.IsNullOrWhiteSpace(message.SessionId)))
            {
                explicitFailures[identifier] = new BulkOperationFailure(
                    identifier,
                    BulkOperationFailureKind.NonRetryable,
                    "Session ID is required for selected deletion on a session-enabled entity");
            }

            foreach (var sessionGroup in requestedMessages
                         .Where(message => !string.IsNullOrWhiteSpace(message.SessionId))
                         .GroupBy(message => message.SessionId!, StringComparer.Ordinal))
            {
                try
                {
                    await using var receiver = await AcceptSessionReceiverAsync(
                        client,
                        entityName,
                        subscription,
                        sessionGroup.Key,
                        ct);
                    await ProcessSelectedMessagesAsync(
                        receiver,
                        sessionGroup.ToList(),
                        BulkOperationType.Delete,
                        requestedMessages.Count,
                        "Deleted",
                        static (activeReceiver, message, token) => activeReceiver.CompleteMessageAsync(message, token),
                        succeeded,
                        failureExceptions,
                        progress,
                        ct);
                }
                catch (ServiceBusException ex)
                {
                    foreach (var identifier in sessionGroup)
                    {
                        failureExceptions[identifier] = ex;
                    }
                }
            }
        }
        else
        {
            var receiverOptions = new ServiceBusReceiverOptions
            {
                ReceiveMode = ServiceBusReceiveMode.PeekLock,
                SubQueue = deadLetter ? SubQueue.DeadLetter : SubQueue.None
            };

            await using var receiver = subscription != null
                ? client.CreateReceiver(entityName, subscription, receiverOptions)
                : client.CreateReceiver(entityName, receiverOptions);
            await ProcessSelectedMessagesAsync(
                receiver,
                requestedMessages,
                BulkOperationType.Delete,
                requestedMessages.Count,
                "Deleted",
                static (activeReceiver, message, token) => activeReceiver.CompleteMessageAsync(message, token),
                succeeded,
                failureExceptions,
                progress,
                ct);
        }

        var failed = requestedMessages
            .Where(identifier => !succeeded.Contains(identifier))
            .ToList();
        var failures = failed
            .Select(identifier => explicitFailures.TryGetValue(identifier, out var explicitFailure)
                ? explicitFailure
                : failureExceptions.TryGetValue(identifier, out var ex)
                    ? CreateFailure(identifier, ex)
                    : new BulkOperationFailure(identifier, BulkOperationFailureKind.Retryable, "Message was not completed before the operation finished"))
            .ToList();

        return new BulkOperationExecutionResult(
            BulkOperationType.Delete,
            requestedMessages.Count,
            succeeded.Count,
            failed,
            $"Deleted {succeeded.Count} of {requestedMessages.Count} message(s)",
            CanResume: failures.Any(f => f.Kind == BulkOperationFailureKind.Retryable),
            Failures: failures,
            CompletionStatus: ct.IsCancellationRequested ? BulkOperationCompletionStatus.Cancelled : null);
    }

    public static async Task<BulkOperationExecutionResult> ResendMessagesDetailedAsync(
        ServiceBusClient client,
        string entityName,
        IEnumerable<MessageInfo> messages,
        IProgress<BulkOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        await using var sender = client.CreateSender(entityName);

        var sentCount = 0;
        // Avoid allocation if already a list
        var messageList = messages as IList<MessageInfo> ?? messages.ToList();
        var failed = new List<MessageIdentifier>();
        var failures = new List<BulkOperationFailure>();
        var processedCount = 0;

        for (var i = 0; i < messageList.Count; i += ResendBatchSize)
        {
            if (ct.IsCancellationRequested) break;

            // Calculate batch bounds to avoid Skip/Take allocations
            var batchSize = Math.Min(ResendBatchSize, messageList.Count - i);
            var serviceBusMessages = new List<ServiceBusMessage>(batchSize);
            var sourceBatch = new List<MessageInfo>(batchSize);

            for (var j = 0; j < batchSize; j++)
            {
                var msg = messageList[i + j];
                sourceBatch.Add(msg);
                var sbMsg = msg.RawBody is null ? new ServiceBusMessage(msg.Body) : new ServiceBusMessage(msg.RawBody);
                if (msg.NonDataBody != null)
                {
                    sbMsg.GetRawAmqpMessage().Body = msg.NonDataBody;
                }

                ApplyMessageProperties(sbMsg, msg.ContentType, msg.CorrelationId, null, msg.SessionId,
                    msg.Subject, msg.To, msg.ReplyTo, msg.ReplyToSessionId, msg.PartitionKey,
                    msg.TimeToLive, null, msg.Properties);
                serviceBusMessages.Add(sbMsg);
            }

            try
            {
                await sender.SendMessagesAsync(serviceBusMessages, ct);
                sentCount += batchSize;
                processedCount += batchSize;
                progress?.Report(new BulkOperationProgress(
                    BulkOperationType.Resend,
                    processedCount,
                    messageList.Count,
                    $"Processed {processedCount} of {messageList.Count} message(s)"));
            }
            catch (ServiceBusException ex) when (MayHaveBeenAccepted(ex))
            {
                // Sending the batch again could duplicate every message in it.
                Log.Warning(ex, "Batch send outcome is unknown, not retrying");
                foreach (var message in sourceBatch)
                {
                    var identifier = new MessageIdentifier(message.SequenceNumber, message.MessageId);
                    failed.Add(identifier);
                    failures.Add(CreateSendFailure(identifier, ex));
                }

                processedCount += batchSize;
                progress?.Report(new BulkOperationProgress(
                    BulkOperationType.Resend,
                    processedCount,
                    messageList.Count,
                    $"Processed {processedCount} of {messageList.Count} message(s)"));
            }
            catch (ServiceBusException ex)
            {
                // The broker refused the batch as a whole, try sending individually
                Log.Debug(ex, "Batch send failed, attempting individual message sends");
                for (var index = 0; index < serviceBusMessages.Count; index++)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        var sbMsg = serviceBusMessages[index];
                        await sender.SendMessageAsync(sbMsg, ct);
                        sentCount++;
                        processedCount++;
                        progress?.Report(new BulkOperationProgress(
                            BulkOperationType.Resend,
                            processedCount,
                            messageList.Count,
                            $"Processed {processedCount} of {messageList.Count} message(s)"));
                    }
                    catch (ServiceBusException innerEx)
                    {
                        // Individual message failed, continue with others
                        Log.Debug(innerEx, "Failed to send individual message, continuing with remaining messages");
                        var failedMessage = sourceBatch[index];
                        var identifier = new MessageIdentifier(failedMessage.SequenceNumber, failedMessage.MessageId);
                        failed.Add(identifier);
                        failures.Add(CreateSendFailure(identifier, innerEx));
                        processedCount++;
                        progress?.Report(new BulkOperationProgress(
                            BulkOperationType.Resend,
                            processedCount,
                            messageList.Count,
                            $"Processed {processedCount} of {messageList.Count} message(s)"));
                    }
                }
            }
        }

        return new BulkOperationExecutionResult(
            BulkOperationType.Resend,
            messageList.Count,
            sentCount,
            failed,
            $"Resent {sentCount} of {messageList.Count} message(s)",
            CanResume: failures.Any(f => f.Kind == BulkOperationFailureKind.Retryable),
            Failures: failures,
            CompletionStatus: ct.IsCancellationRequested ? BulkOperationCompletionStatus.Cancelled : null);
    }

    public static async Task<BulkOperationExecutionResult> ResubmitDeadLetterMessagesDetailedAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        IEnumerable<MessageInfo> messages,
        IProgress<BulkOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var messageList = messages.ToList();
        var requestedMessages = messageList
            .Select(message => new MessageIdentifier(message.SequenceNumber, message.MessageId, message.SessionId))
            .ToList();
        var succeeded = new HashSet<MessageIdentifier>();
        var failureExceptions = new Dictionary<MessageIdentifier, ServiceBusException>();
        // Sent to the main queue but still in the DLQ; retrying would send a duplicate.
        var sentButNotCompleted = new HashSet<long>();
        var failedSends = new HashSet<long>();

        await using var sender = client.CreateSender(entityName);

        async Task ResubmitAsync(ServiceBusReceiver receiver, ServiceBusReceivedMessage deadLetterMessage, CancellationToken token)
        {
            var newMessage = CreateResubmittedMessage(deadLetterMessage);
            try
            {
                await sender.SendMessageAsync(newMessage, token);
            }
            catch
            {
                failedSends.Add(deadLetterMessage.SequenceNumber);
                throw;
            }

            try
            {
                await receiver.CompleteMessageAsync(deadLetterMessage, token);
            }
            catch
            {
                sentButNotCompleted.Add(deadLetterMessage.SequenceNumber);
                throw;
            }
        }

        // Plain receiver even for session entities: subqueues do not support session receivers.
        var receiverOptions = new ServiceBusReceiverOptions
        {
            ReceiveMode = ServiceBusReceiveMode.PeekLock,
            SubQueue = SubQueue.DeadLetter
        };

        await using var receiver = subscription != null
            ? client.CreateReceiver(entityName, subscription, receiverOptions)
            : client.CreateReceiver(entityName, receiverOptions);
        await ProcessSelectedMessagesAsync(
            receiver,
            requestedMessages,
            BulkOperationType.ResubmitDeadLetter,
            requestedMessages.Count,
            "Resubmitted",
            ResubmitAsync,
            succeeded,
            failureExceptions,
            progress,
            ct);

        var failed = requestedMessages.Where(identifier => !succeeded.Contains(identifier)).ToList();
        var failures = failed
            .Select(identifier => sentButNotCompleted.Contains(identifier.SequenceNumber)
                ? new BulkOperationFailure(identifier, BulkOperationFailureKind.NonRetryable, "Sent to the queue, but the dead-letter copy could not be removed")
                : failureExceptions.TryGetValue(identifier, out var ex)
                    ? failedSends.Contains(identifier.SequenceNumber) ? CreateSendFailure(identifier, ex) : CreateFailure(identifier, ex)
                    : new BulkOperationFailure(identifier, BulkOperationFailureKind.Retryable, "Message was not received from the dead-letter queue before the operation finished"))
            .ToList();

        return new BulkOperationExecutionResult(
            BulkOperationType.ResubmitDeadLetter,
            messageList.Count,
            succeeded.Count,
            failed,
            $"Resubmitted {succeeded.Count} of {messageList.Count} message(s)",
            CanResume: failures.Any(f => f.Kind == BulkOperationFailureKind.Retryable),
            Failures: failures,
            CompletionStatus: ct.IsCancellationRequested ? BulkOperationCompletionStatus.Cancelled : null);
    }

    private static async Task ProcessSelectedMessagesAsync(
        ServiceBusReceiver receiver,
        IReadOnlyCollection<MessageIdentifier> requestedMessages,
        BulkOperationType operationType,
        int totalRequestedCount,
        string completedVerb,
        Func<ServiceBusReceiver, ServiceBusReceivedMessage, CancellationToken, Task> settleAsync,
        HashSet<MessageIdentifier> succeeded,
        Dictionary<MessageIdentifier, ServiceBusException> failureExceptions,
        IProgress<BulkOperationProgress>? progress,
        CancellationToken ct)
    {
        var remaining = requestedMessages.ToHashSet();
        var heldMessages = new List<ServiceBusReceivedMessage>();
        var consecutiveEmptyBatches = 0;
        var scannedMessages = 0;

        try
        {
            while (remaining.Count > 0 &&
                   consecutiveEmptyBatches < MaxEmptyBatches &&
                   scannedMessages < MaxSelectedMessageScanCount &&
                   !ct.IsCancellationRequested)
            {
                var receivedMessages = await receiver.ReceiveMessagesAsync(DeleteBatchSize, DeleteReceiveTimeout, ct);
                if (receivedMessages.Count == 0)
                {
                    consecutiveEmptyBatches++;
                    continue;
                }

                consecutiveEmptyBatches = 0;
                scannedMessages += receivedMessages.Count;
                foreach (var receivedMessage in receivedMessages)
                {
                    MessageIdentifier? matchedIdentifier = null;
                    foreach (var identifier in remaining)
                    {
                        if (identifier.SequenceNumber == receivedMessage.SequenceNumber &&
                            (string.IsNullOrEmpty(identifier.MessageId) ||
                             string.Equals(identifier.MessageId, receivedMessage.MessageId, StringComparison.Ordinal)) &&
                            (string.IsNullOrWhiteSpace(identifier.SessionId) ||
                             string.Equals(identifier.SessionId, receivedMessage.SessionId, StringComparison.Ordinal)))
                        {
                            matchedIdentifier = identifier;
                            break;
                        }
                    }

                    if (matchedIdentifier == null)
                    {
                        // Keep non-target messages locked until scan completes. Immediate abandon
                        // can redeliver same head messages and starve selected messages behind them.
                        heldMessages.Add(receivedMessage);
                        continue;
                    }

                    var identifierToSettle = matchedIdentifier.Value;
                    remaining.Remove(identifierToSettle);
                    try
                    {
                        await settleAsync(receiver, receivedMessage, ct);
                        succeeded.Add(identifierToSettle);
                    }
                    catch (ServiceBusException ex)
                    {
                        failureExceptions[identifierToSettle] = ex;
                        heldMessages.Add(receivedMessage);
                        Log.Debug(ex, "Failed to settle selected message {SequenceNumber}", receivedMessage.SequenceNumber);
                    }

                    var processedCount = succeeded.Count + failureExceptions.Count;
                    progress?.Report(new BulkOperationProgress(
                        operationType,
                        processedCount,
                        totalRequestedCount,
                        $"{completedVerb} {processedCount} of {totalRequestedCount} message(s)"));
                }
            }
        }
        finally
        {
            await ReleaseMessagesAsync(receiver, heldMessages);
        }
    }

    private static ServiceBusMessage CreateResubmittedMessage(ServiceBusReceivedMessage deadLetterMessage)
    {
        var message = new ServiceBusMessage
        {
            ContentType = deadLetterMessage.ContentType,
            CorrelationId = deadLetterMessage.CorrelationId,
            Subject = deadLetterMessage.Subject,
            To = deadLetterMessage.To,
            ReplyTo = deadLetterMessage.ReplyTo,
            ReplyToSessionId = deadLetterMessage.ReplyToSessionId,
            SessionId = deadLetterMessage.SessionId
        };

        message.GetRawAmqpMessage().Body = deadLetterMessage.GetRawAmqpMessage().Body;

        if (deadLetterMessage.PartitionKey != null)
        {
            message.PartitionKey = deadLetterMessage.PartitionKey;
        }

        foreach (var property in deadLetterMessage.ApplicationProperties)
        {
            message.ApplicationProperties[property.Key] = property.Value;
        }

        return message;
    }

    /// <summary>
    /// Purges the messages that are in an entity when the purge starts.
    /// </summary>
    public static async Task<BulkOperationExecutionResult> PurgeMessagesDetailedAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        bool deadLetter,
        IProgress<BulkOperationProgress>? progress = null,
        bool requiresSession = false,
        CancellationToken ct = default)
    {
        // Only delete what was there when purge started, so a queue with live traffic still finishes
        // and messages sent after the user confirmed are left alone.
        var purgeStart = DateTimeOffset.UtcNow;
        var deletedCount = 0;

        async Task DrainAsync(ServiceBusReceiver receiver, TimeSpan maxWaitTime)
        {
            var reachedNewMessages = false;
            while (!reachedNewMessages && !ct.IsCancellationRequested)
            {
                var msgs = await receiver.ReceiveMessagesAsync(PurgeBatchSize, maxWaitTime, ct);
                if (msgs.Count == 0) break;

                var existing = msgs.Where(m => m.EnqueuedTime < purgeStart).ToList();
                var arrivedLater = msgs.Where(m => m.EnqueuedTime >= purgeStart).ToList();
                reachedNewMessages = arrivedLater.Count > 0;
                await Task.WhenAll(existing.Select(async message =>
                {
                    await receiver.CompleteMessageAsync(message, ct);
                    Interlocked.Increment(ref deletedCount);
                }));
                await Task.WhenAll(arrivedLater.Select(m => receiver.AbandonMessageAsync(m, cancellationToken: CancellationToken.None)));
                progress?.Report(new BulkOperationProgress(
                    BulkOperationType.Purge,
                    deletedCount,
                    0,
                    $"Purged {deletedCount} message(s)"));
            }
        }

        async Task DrainSessionsAsync()
        {
            // Sessions with nothing left to purge stay locked until the end, so the broker offers the next one.
            var finishedSessions = new Dictionary<string, ServiceBusSessionReceiver>(StringComparer.Ordinal);
            var offeredAgain = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                while (!ct.IsCancellationRequested &&
                       await TryAcceptNextSessionAsync(client, entityName, subscription, ct) is { } session)
                {
                    if (finishedSessions.Remove(session.SessionId, out var expired))
                    {
                        // The held lock ran out. Go on, unless the same sessions keep coming back with nothing deleted.
                        await expired.DisposeAsync();
                        if (!offeredAgain.Add(session.SessionId))
                        {
                            await session.DisposeAsync();
                            break;
                        }
                    }

                    var deletedBefore = deletedCount;
                    try
                    {
                        await DrainAsync(session, SessionPurgeReceiveTimeout);
                    }
                    catch
                    {
                        await session.DisposeAsync();
                        throw;
                    }

                    if (deletedCount == deletedBefore)
                    {
                        finishedSessions[session.SessionId] = session;
                    }
                    else
                    {
                        offeredAgain.Clear();
                        await session.DisposeAsync();
                    }
                }
            }
            finally
            {
                foreach (var session in finishedSessions.Values)
                {
                    await session.DisposeAsync();
                }
            }
        }

        string? problem = null;
        try
        {
            if (requiresSession && !deadLetter)
            {
                await DrainSessionsAsync();
                if (!ct.IsCancellationRequested)
                {
                    problem = await FindLeftoverProblemAsync(client, entityName, subscription, purgeStart, ct);
                }
            }
            else
            {
                await using var receiver = CreateReceiver(client, entityName, subscription, deadLetter);
                await DrainAsync(receiver, PurgeReceiveTimeout);
            }
        }
        catch (Exception ex) when (deletedCount > 0)
        {
            // What was deleted is gone, so report it together with the failure
            Log.Warning(ex, "Purge of {EntityName} stopped after {DeletedCount} message(s)", entityName, deletedCount);
            problem = $"Stopped early: {ex.Message}";
        }

        var summary = deletedCount == 0 && problem == null
            ? "No messages found to purge"
            : $"Purged {deletedCount} message(s)";
        BulkOperationCompletionStatus? status = ct.IsCancellationRequested
            ? BulkOperationCompletionStatus.Cancelled
            : problem != null ? BulkOperationCompletionStatus.PartialFailure : null;
        return new BulkOperationExecutionResult(
            BulkOperationType.Purge,
            deletedCount,
            deletedCount,
            [],
            problem == null ? summary : $"{summary}. {problem}",
            CompletionStatus: status);
    }

    /// <summary>
    /// Peeks at the oldest messages, which also shows messages in sessions locked by another receiver.
    /// Returns null when nothing from before the cutoff is left.
    /// </summary>
    private static async Task<string?> FindLeftoverProblemAsync(
        ServiceBusClient client,
        string entityName,
        string? subscription,
        DateTimeOffset cutoff,
        CancellationToken ct)
    {
        await using var receiver = CreateReceiver(client, entityName, subscription, deadLetter: false);
        try
        {
            var oldest = await receiver.PeekMessagesAsync(PurgeBatchSize, 0, ct);
            return oldest.Any(message => message.EnqueuedTime < cutoff && message.State == ServiceBusMessageState.Active)
                ? "Some sessions still have messages, they may be in use elsewhere"
                : null;
        }
        catch (ServiceBusException ex)
        {
            Log.Warning(ex, "Could not check {EntityName} for messages left after the purge", entityName);
            return "Could not check whether messages are left";
        }
    }

    internal static bool MayHaveBeenAccepted(ServiceBusException ex) =>
        ex.Reason is ServiceBusFailureReason.ServiceTimeout
            or ServiceBusFailureReason.ServiceCommunicationProblem
            or ServiceBusFailureReason.GeneralError;

    private static BulkOperationFailure CreateSendFailure(MessageIdentifier identifier, ServiceBusException ex) =>
        MayHaveBeenAccepted(ex)
            ? new BulkOperationFailure(
                identifier,
                BulkOperationFailureKind.NonRetryable,
                $"{ex.Reason}: the message may already have been sent. Check the target before sending it again")
            : CreateFailure(identifier, ex);

    private static BulkOperationFailure CreateFailure(MessageIdentifier identifier, ServiceBusException ex)
    {
        var kind = ex.IsTransient
            ? BulkOperationFailureKind.Retryable
            : BulkOperationFailureKind.NonRetryable;

        return new BulkOperationFailure(identifier, kind, ex.Reason.ToString());
    }
}
