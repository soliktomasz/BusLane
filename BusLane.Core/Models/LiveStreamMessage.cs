namespace BusLane.Models;

public record LiveStreamMessage(
    string MessageId,
    string? CorrelationId,
    string? ContentType,
    string Body,
    DateTimeOffset EnqueuedAt,
    string EntityName,
    string EntityType, // "Queue" or "Subscription"
    string? TopicName, // Only for subscriptions
    long SequenceNumber,
    string? SessionId,
    IDictionary<string, object> Properties
)
{
    public bool IsBodyIntact { get; init; } = true;

    private const int MaxPreviewLength = 200;

    public string BodyPreview => string.IsNullOrEmpty(Body)
        ? string.Empty
        : Body.Length <= MaxPreviewLength
            ? Body.ReplaceLineEndings(" ")
            : Body[..MaxPreviewLength].ReplaceLineEndings(" ") + "...";
}
