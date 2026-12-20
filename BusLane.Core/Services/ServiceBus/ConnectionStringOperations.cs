namespace BusLane.Services.ServiceBus;

using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using BusLane.Models;
using Serilog;

/// <summary>
/// Service Bus operations using a connection string for authentication.
/// Uses connection pooling to share clients across tabs with the same connection string.
/// </summary>
public class ConnectionStringOperations : ServiceBusOperationsBase, IConnectionStringOperations
{
    private readonly string _connectionString;
    private readonly ServiceBusClientPool _clientPool;
    private readonly bool _ownsClientPool;
    private readonly Lazy<ServiceBusAdministrationClient> _adminClient;
    private readonly Lazy<ServiceBusClient> _client;
    private bool _disposed;

    public ConnectionStringOperations(string connectionString, ServiceBusClientPool? clientPool = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _ownsClientPool = clientPool == null;
        _clientPool = clientPool ?? new ServiceBusClientPool();
        _adminClient = new Lazy<ServiceBusAdministrationClient>(() =>
            _clientPool.GetAdminClient(_connectionString));
        _client = new Lazy<ServiceBusClient>(() => _clientPool.GetClient(_connectionString));
    }

    public override ServiceBusClient GetClient() => _client.Value;
    protected override ServiceBusAdministrationClient AdminClient => _adminClient.Value;
    protected override string ReauthenticateHint => "Sign in again or refresh the connection.";

    protected override async Task ProbeAsync(CancellationToken ct)
    {
        await foreach (var _ in AdminClient.GetQueuesAsync(ct))
        {
            break;
        }
    }

    public async Task<IEnumerable<QueueInfo>> GetQueuesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        
        // First, collect all queue properties
        var queueProperties = new List<QueueProperties>();
        await foreach (var queue in AdminClient.GetQueuesAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            queueProperties.Add(queue);
        }

        if (queueProperties.Count == 0)
            return [];

        ct.ThrowIfCancellationRequested();

        var runtimeByName = new Dictionary<string, QueueRuntimeProperties>(StringComparer.OrdinalIgnoreCase);
        await foreach (var runtime in AdminClient.GetQueuesRuntimePropertiesAsync(ct))
        {
            runtimeByName[runtime.Name] = runtime;
        }

        // A queue deleted between the two listings has no runtime info and is left out
        return queueProperties
            .Where(queue => runtimeByName.ContainsKey(queue.Name))
            .Select(queue => MapToQueueInfo(queue, runtimeByName[queue.Name]))
            .ToList();
    }

    public override async Task<QueueInfo?> GetQueueInfoAsync(string queueName, CancellationToken ct = default)
    {
        try
        {
            var queue = await AdminClient.GetQueueAsync(queueName, ct);
            var props = await AdminClient.GetQueueRuntimePropertiesAsync(queueName, ct);
            return MapToQueueInfo(queue.Value, props.Value);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to get queue info for {QueueName}", queueName);
            return null;
        }
    }

    public async Task<IEnumerable<TopicInfo>> GetTopicsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        
        // First, collect all topic properties
        var topicProperties = new List<TopicProperties>();
        await foreach (var topic in AdminClient.GetTopicsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            topicProperties.Add(topic);
        }

        if (topicProperties.Count == 0)
            return [];

        ct.ThrowIfCancellationRequested();

        var runtimeByName = new Dictionary<string, TopicRuntimeProperties>(StringComparer.OrdinalIgnoreCase);
        await foreach (var runtime in AdminClient.GetTopicsRuntimePropertiesAsync(ct))
        {
            runtimeByName[runtime.Name] = runtime;
        }

        return topicProperties
            .Where(topic => runtimeByName.ContainsKey(topic.Name))
            .Select(topic => MapToTopicInfo(topic, runtimeByName[topic.Name]))
            .ToList();
    }

    public async Task<TopicInfo?> GetTopicInfoAsync(string topicName, CancellationToken ct = default)
    {
        try
        {
            var topic = await AdminClient.GetTopicAsync(topicName, ct);
            var props = await AdminClient.GetTopicRuntimePropertiesAsync(topicName, ct);
            return MapToTopicInfo(topic.Value, props.Value);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to get topic info for {TopicName}", topicName);
            return null;
        }
    }

    public override async Task<IEnumerable<SubscriptionInfo>> GetSubscriptionsAsync(string topicName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        
        // First, collect all subscription properties
        var subscriptionProperties = new List<SubscriptionProperties>();
        await foreach (var sub in AdminClient.GetSubscriptionsAsync(topicName, ct))
        {
            ct.ThrowIfCancellationRequested();
            subscriptionProperties.Add(sub);
        }

        if (subscriptionProperties.Count == 0)
            return [];

        var runtimeByName = new Dictionary<string, SubscriptionRuntimeProperties>(StringComparer.OrdinalIgnoreCase);
        await foreach (var runtime in AdminClient.GetSubscriptionsRuntimePropertiesAsync(topicName, ct))
        {
            runtimeByName[runtime.SubscriptionName] = runtime;
        }

        // Combine properties and runtime info
        return (
            from sub in subscriptionProperties
            where runtimeByName.ContainsKey(sub.SubscriptionName)
            let runtime = runtimeByName[sub.SubscriptionName]
            select new SubscriptionInfo(
            sub.SubscriptionName,
            topicName,
            runtime.TotalMessageCount,
            runtime.ActiveMessageCount,
            runtime.DeadLetterMessageCount,
            runtime.AccessedAt,
            sub.RequiresSession,
            sub.LockDuration,
            sub.MaxDeliveryCount,
            sub.DefaultMessageTimeToLive,
            sub.AutoDeleteOnIdle,
            sub.ForwardTo,
            sub.ForwardDeadLetteredMessagesTo,
            sub.EnableBatchedOperations,
            sub.DeadLetteringOnMessageExpiration,
            sub.Status.ToString(),
            runtime.CreatedAt,
            runtime.UpdatedAt,
            runtime.TransferMessageCount,
            runtime.TransferDeadLetterMessageCount
        )).ToList();
    }

    public async Task CreateSubscriptionAsync(
        string topicName,
        SubscriptionCreationOptions options,
        CancellationToken ct = default)
    {
        var sdkOptions = ServiceBusOperations.BuildCreateSubscriptionOptions(topicName, options);
        await AdminClient.CreateSubscriptionAsync(sdkOptions, ct);
    }

    public async Task DeleteSubscriptionAsync(
        string topicName,
        string subscriptionName,
        CancellationToken ct = default)
    {
        await AdminClient.DeleteSubscriptionAsync(topicName, subscriptionName, ct);
    }

    public async Task DeleteQueueAsync(string queueName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueName);
        await AdminClient.DeleteQueueAsync(queueName, ct);
    }

    public async Task DeleteTopicAsync(string topicName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        await AdminClient.DeleteTopicAsync(topicName, ct);
    }

    public async Task UpdateQueueAsync(string queueName, QueueUpdateOptions options, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueName);
        ArgumentNullException.ThrowIfNull(options);

        var queue = (await AdminClient.GetQueueAsync(queueName, ct)).Value;
        if (options.LockDuration.HasValue)
        {
            queue.LockDuration = options.LockDuration.Value;
        }

        if (options.DefaultMessageTimeToLive.HasValue)
        {
            queue.DefaultMessageTimeToLive = options.DefaultMessageTimeToLive.Value;
        }

        if (options.DeadLetteringOnMessageExpiration.HasValue)
        {
            queue.DeadLetteringOnMessageExpiration = options.DeadLetteringOnMessageExpiration.Value;
        }

        if (options.EnableBatchedOperations.HasValue)
        {
            queue.EnableBatchedOperations = options.EnableBatchedOperations.Value;
        }

        if (options.MaxDeliveryCount.HasValue)
        {
            queue.MaxDeliveryCount = options.MaxDeliveryCount.Value;
        }

        await AdminClient.UpdateQueueAsync(queue, ct);
    }

    public async Task UpdateTopicAsync(string topicName, TopicUpdateOptions options, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        ArgumentNullException.ThrowIfNull(options);

        var topic = (await AdminClient.GetTopicAsync(topicName, ct)).Value;
        if (options.DefaultMessageTimeToLive.HasValue)
        {
            topic.DefaultMessageTimeToLive = options.DefaultMessageTimeToLive.Value;
        }

        if (options.EnableBatchedOperations.HasValue)
        {
            topic.EnableBatchedOperations = options.EnableBatchedOperations.Value;
        }

        await AdminClient.UpdateTopicAsync(topic, ct);
    }

    public async Task UpdateSubscriptionAsync(
        string topicName,
        string subscriptionName,
        SubscriptionUpdateOptions options,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionName);
        ArgumentNullException.ThrowIfNull(options);

        var subscription = (await AdminClient.GetSubscriptionAsync(topicName, subscriptionName, ct)).Value;
        if (options.LockDuration.HasValue)
        {
            subscription.LockDuration = options.LockDuration.Value;
        }

        if (options.MaxDeliveryCount.HasValue)
        {
            subscription.MaxDeliveryCount = options.MaxDeliveryCount.Value;
        }

        if (options.DefaultMessageTimeToLive.HasValue)
        {
            subscription.DefaultMessageTimeToLive = options.DefaultMessageTimeToLive.Value;
        }

        if (options.AutoDeleteOnIdle.HasValue)
        {
            subscription.AutoDeleteOnIdle = options.AutoDeleteOnIdle.Value;
        }

        if (options.ForwardTo != null)
        {
            subscription.ForwardTo = string.IsNullOrWhiteSpace(options.ForwardTo) ? null : options.ForwardTo;
        }

        if (options.ForwardDeadLetteredMessagesTo != null)
        {
            subscription.ForwardDeadLetteredMessagesTo = string.IsNullOrWhiteSpace(options.ForwardDeadLetteredMessagesTo)
                ? null
                : options.ForwardDeadLetteredMessagesTo;
        }

        if (options.EnableBatchedOperations.HasValue)
        {
            subscription.EnableBatchedOperations = options.EnableBatchedOperations.Value;
        }

        if (options.DeadLetteringOnMessageExpiration.HasValue)
        {
            subscription.DeadLetteringOnMessageExpiration = options.DeadLetteringOnMessageExpiration.Value;
        }

        await AdminClient.UpdateSubscriptionAsync(subscription, ct);
    }

    public async Task<NamespaceInfo?> GetNamespaceInfoAsync(CancellationToken ct = default)
    {
        try
        {
            var queueNames = new List<string>();
            var topicNames = new List<string>();

            await foreach (var queue in AdminClient.GetQueuesAsync(ct))
                queueNames.Add(queue.Name);

            await foreach (var topic in AdminClient.GetTopicsAsync(ct))
                topicNames.Add(topic.Name);

            return new NamespaceInfo(
                ExtractNamespaceFromConnectionString(),
                queueNames.Count,
                topicNames.Count,
                queueNames.AsReadOnly(),
                topicNames.AsReadOnly()
            );
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to get namespace info");
            return null;
        }
    }

    public async Task<(bool IsValid, string? EntityName, string? Endpoint, string? ErrorMessage)> ValidateAsync(CancellationToken ct = default)
    {
        try
        {
            var (endpoint, entityPath) = ParseConnectionString();

            if (endpoint == null)
                return (false, null, null, "Invalid connection string format: missing endpoint");

            if (!string.IsNullOrEmpty(entityPath))
                return (true, entityPath, endpoint, null);

            // Namespace-level connection string - validate by listing entities
            await foreach (var _ in AdminClient.GetQueuesAsync(ct))
                break;

            return (true, null, endpoint, null);
        }
        catch (Exception ex)
        {
            var correlationId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            Log.Error(ex, "Connection validation failed. Correlation ID: {CorrelationId}", correlationId);
            return (false, null, null, $"Connection validation failed. Reference: {correlationId}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        // Return the client to the pool instead of disposing directly
        if (_client.IsValueCreated)
        {
            if (_ownsClientPool)
            {
                await _clientPool.DisposeAsync();
            }
            else
            {
                await _clientPool.ReturnClientAsync(_connectionString, _client.Value);
            }
        }

        // ServiceBusAdministrationClient doesn't implement IAsyncDisposable
        // It's lightweight and will be garbage collected
    }

    #region Private Helpers

    private static QueueInfo MapToQueueInfo(QueueProperties queue, QueueRuntimeProperties props) => new(
        queue.Name,
        props.TotalMessageCount,
        props.ActiveMessageCount,
        props.DeadLetterMessageCount,
        props.ScheduledMessageCount,
        props.SizeInBytes,
        props.AccessedAt,
        queue.RequiresSession,
        queue.DefaultMessageTimeToLive,
        queue.LockDuration,
        queue.MaxDeliveryCount,
        queue.DeadLetteringOnMessageExpiration,
        queue.RequiresDuplicateDetection ? queue.DuplicateDetectionHistoryTimeWindow : null,
        queue.MaxSizeInMegabytes,
        queue.EnablePartitioning,
        queue.EnableBatchedOperations,
        queue.ForwardTo,
        queue.ForwardDeadLetteredMessagesTo
    );

    private static TopicInfo MapToTopicInfo(TopicProperties topic, TopicRuntimeProperties props) => new(
        topic.Name,
        props.SizeInBytes,
        props.SubscriptionCount,
        props.AccessedAt,
        topic.DefaultMessageTimeToLive
    )
    {
        DuplicateDetectionHistoryTimeWindow = topic.RequiresDuplicateDetection ? topic.DuplicateDetectionHistoryTimeWindow : null,
        MaxSizeInMegabytes = topic.MaxSizeInMegabytes,
        EnablePartitioning = topic.EnablePartitioning,
        EnableBatchedOperations = topic.EnableBatchedOperations
    };

    private string? ExtractNamespaceFromConnectionString()
    {
        var (endpoint, _) = ParseConnectionString();
        if (endpoint == null) return null;

        var dotIndex = endpoint.IndexOf('.');
        return dotIndex > 0 ? endpoint[..dotIndex] : null;
    }

    private (string? Endpoint, string? EntityPath) ParseConnectionString()
    {
        string? endpoint = null;
        string? entityPath = null;

        foreach (var part in _connectionString.Split(';'))
        {
            if (part.StartsWith("Endpoint=sb://", StringComparison.OrdinalIgnoreCase))
                endpoint = part["Endpoint=sb://".Length..].TrimEnd('/');
            else if (part.StartsWith("EntityPath=", StringComparison.OrdinalIgnoreCase))
                entityPath = part["EntityPath=".Length..];
        }

        return (endpoint, entityPath);
    }

    #endregion
}
