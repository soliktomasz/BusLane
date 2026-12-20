namespace BusLane.Models;

using System.Text;
using Azure.Core.Amqp;

public record MessageInfo(
    string MessageId,
    string? CorrelationId,
    string? ContentType,
    string Body,
    DateTimeOffset EnqueuedTime,
    DateTimeOffset? ScheduledEnqueueTime,
    long SequenceNumber,
    int DeliveryCount,
    string? SessionId,
    IDictionary<string, object> Properties,
    // Additional properties
    string? Subject = null,
    string? To = null,
    string? ReplyTo = null,
    string? ReplyToSessionId = null,
    string? PartitionKey = null,
    TimeSpan? TimeToLive = null,
    DateTimeOffset? ExpiresAt = null,
    string? LockToken = null,
    DateTimeOffset? LockedUntil = null,
    // Dead letter specific properties
    string? DeadLetterSource = null,
    string? DeadLetterReason = null,
    string? DeadLetterErrorDescription = null
)
{
    // Original bytes, so resend does not round-trip non-UTF-8 bodies through Body (a string).
    public BinaryData? RawBody { get; init; }

    // Set instead of RawBody for AMQP value/sequence bodies (JMS clients), so resend keeps the body type.
    public AmqpMessageBody? NonDataBody { get; init; }

    // False when Body cannot be turned back into what was received, so sending the text would change the message.
    public bool IsBodyIntact =>
        NonDataBody == null &&
        (RawBody == null || Encoding.UTF8.GetBytes(Body).AsSpan().SequenceEqual(RawBody.ToMemory().Span));

    // Pre-computed truncated body preview for efficient list rendering
    // Limit to ~200 chars to avoid performance issues with large message bodies
    private const int MaxPreviewLength = 200;

    public string BodyPreview { get; } = string.IsNullOrEmpty(Body)
        ? string.Empty
        : Body.Length <= MaxPreviewLength
            ? Body.ReplaceLineEndings(" ")
            : Body[..MaxPreviewLength].ReplaceLineEndings(" ") + "…";

    public bool IsBodyXml
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Body)) return false;

            var trimmed = Body.Trim();
            return trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) ||
                   (trimmed.StartsWith("<") && trimmed.Contains("</", StringComparison.Ordinal) && trimmed.EndsWith(">"));
        }
    }
}
