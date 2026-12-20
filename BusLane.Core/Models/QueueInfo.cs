namespace BusLane.Models;

using BusLane.Models.Entities;

/// <summary>
/// Represents an Azure Service Bus queue with its properties and metrics.
/// </summary>
public record QueueInfo(
    string Name,
    long MessageCount,
    long ActiveMessageCount,
    long DeadLetterCount,
    long ScheduledCount,
    long SizeInBytes,
    DateTimeOffset? AccessedAt,
    bool RequiresSession,
    TimeSpan DefaultMessageTtl,
    TimeSpan LockDuration,
    int? MaxDeliveryCount = null,
    bool? DeadLetteringOnMessageExpiration = null,
    TimeSpan? DuplicateDetectionHistoryTimeWindow = null,
    long? MaxSizeInMegabytes = null,
    bool? EnablePartitioning = null,
    bool? EnableBatchedOperations = null,
    string? ForwardTo = null,
    string? ForwardDeadLetteredMessagesTo = null
) : IMessageEntity;
