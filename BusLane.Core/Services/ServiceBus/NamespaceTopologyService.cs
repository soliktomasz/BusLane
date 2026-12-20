namespace BusLane.Services.ServiceBus;

using System.Text.Json;
using BusLane.Models;

/// <summary>
/// Exports, compares, and applies non-destructive Service Bus namespace topology documents.
/// </summary>
public interface INamespaceTopologyService
{
    /// <summary>
    /// Exports queues, topics, subscriptions, and rules from the connected namespace.
    /// </summary>
    /// <param name="operations">Service Bus operations used to inspect the namespace.</param>
    /// <param name="ct">Cancellation token for the export operation.</param>
    /// <returns>A portable namespace topology document.</returns>
    Task<NamespaceTopologyDocument> ExportAsync(IServiceBusOperations operations, CancellationToken ct = default);

    /// <summary>
    /// Builds a non-destructive import plan by comparing a document with the connected namespace.
    /// </summary>
    /// <param name="operations">Service Bus operations used to inspect current entities.</param>
    /// <param name="document">Topology document to compare.</param>
    /// <param name="ct">Cancellation token for the comparison operation.</param>
    /// <returns>Import plan containing create, update, and skip actions.</returns>
    Task<TopologyImportPlan> BuildImportPlanAsync(IServiceBusOperations operations, NamespaceTopologyDocument document, CancellationToken ct = default);

    /// <summary>
    /// Applies the create and update actions from an import plan.
    /// </summary>
    /// <param name="operations">Service Bus operations used to mutate namespace entities.</param>
    /// <param name="document">Topology document that contains desired entity settings.</param>
    /// <param name="plan">Plan produced by <see cref="BuildImportPlanAsync"/>.</param>
    /// <param name="ct">Cancellation token for the apply operation.</param>
    Task ApplyImportPlanAsync(IServiceBusOperations operations, NamespaceTopologyDocument document, TopologyImportPlan plan, CancellationToken ct = default);
}

public static class NamespaceTopologySerializer
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string Serialize(NamespaceTopologyDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.Serialize(document, Options);
    }

    public static NamespaceTopologyDocument Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var document = JsonSerializer.Deserialize<NamespaceTopologyDocument>(json, Options)
            ?? throw new InvalidOperationException("Namespace topology document is empty.");
        if (document.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Unsupported namespace topology schema version {document.SchemaVersion}. Current version is {CurrentSchemaVersion}.");
        }

        return document;
    }
}

/// <summary>
/// Default namespace topology service implementation.
/// </summary>
public class NamespaceTopologyService : INamespaceTopologyService
{
    private readonly Func<DateTimeOffset> _nowProvider;

    public NamespaceTopologyService(Func<DateTimeOffset>? nowProvider = null)
    {
        _nowProvider = nowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public async Task<NamespaceTopologyDocument> ExportAsync(IServiceBusOperations operations, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operations);

        var queues = (await operations.GetQueuesAsync(ct))
            .OrderBy(q => q.Name, StringComparer.OrdinalIgnoreCase)
            .Select(q => new QueueTopology(
                q.Name,
                q.RequiresSession,
                q.DefaultMessageTtl,
                q.LockDuration,
                q.DeadLetteringOnMessageExpiration,
                q.EnableBatchedOperations,
                q.MaxDeliveryCount,
                q.DuplicateDetectionHistoryTimeWindow,
                ExportMaxSize(q.MaxSizeInMegabytes, q.EnablePartitioning),
                q.EnablePartitioning,
                q.ForwardTo,
                q.ForwardDeadLetteredMessagesTo))
            .ToList();

        var topics = new List<TopicTopology>();
        foreach (var topic in (await operations.GetTopicsAsync(ct)).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            var subscriptions = new List<SubscriptionTopology>();
            foreach (var subscription in (await operations.GetSubscriptionsAsync(topic.Name, ct)).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                var rules = (await operations.GetSubscriptionRulesAsync(topic.Name, subscription.Name, ct))
                    .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new RuleTopology(
                        r.Name,
                        r.FilterType,
                        r.DisplayExpression,
                        r.SqlExpression,
                        r.ActionExpression,
                        r.CorrelationProperties,
                        r.TypedCorrelationProperties))
                    .ToList();

                subscriptions.Add(new SubscriptionTopology(
                    subscription.Name,
                    subscription.RequiresSession,
                    subscription.LockDuration,
                    subscription.MaxDeliveryCount,
                    subscription.DefaultMessageTimeToLive,
                    subscription.AutoDeleteOnIdle,
                    subscription.ForwardTo,
                    subscription.ForwardDeadLetteredMessagesTo,
                    subscription.EnableBatchedOperations,
                    subscription.DeadLetteringOnMessageExpiration,
                    rules));
            }

            topics.Add(new TopicTopology(
                topic.Name,
                topic.DefaultMessageTtl,
                topic.EnableBatchedOperations,
                subscriptions,
                topic.DuplicateDetectionHistoryTimeWindow,
                ExportMaxSize(topic.MaxSizeInMegabytes, topic.EnablePartitioning),
                topic.EnablePartitioning));
        }

        return new NamespaceTopologyDocument(
            NamespaceTopologySerializer.CurrentSchemaVersion,
            _nowProvider(),
            queues,
            topics);
    }

    /// <inheritdoc />
    public async Task<TopologyImportPlan> BuildImportPlanAsync(
        IServiceBusOperations operations,
        NamespaceTopologyDocument document,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(document);

        var actions = new List<TopologyImportAction>();
        var existingQueues = (await operations.GetQueuesAsync(ct)).ToDictionary(q => q.Name, StringComparer.OrdinalIgnoreCase);
        var existingTopics = (await operations.GetTopicsAsync(ct)).ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var queue in document.Queues.OrderBy(q => q.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!existingQueues.TryGetValue(queue.Name, out var existingQueue))
            {
                actions.Add(new TopologyImportAction(TopologyImportActionType.CreateQueue, queue.Name, $"Create queue {queue.Name}{DescribeSkippedForwarding(queue)}{DescribeSkippedSize(queue.EnablePartitioning)}"));
            }
            else if (QueueNeedsUpdate(existingQueue, queue))
            {
                actions.Add(new TopologyImportAction(TopologyImportActionType.UpdateQueue, queue.Name, $"Update queue {queue.Name}"));
            }
            else
            {
                actions.Add(new TopologyImportAction(TopologyImportActionType.Skip, queue.Name, $"Queue {queue.Name} already matches"));
            }
        }

        foreach (var topic in document.Topics.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            var topicExists = existingTopics.TryGetValue(topic.Name, out var existingTopic);
            if (!topicExists)
            {
                actions.Add(new TopologyImportAction(TopologyImportActionType.CreateTopic, topic.Name, $"Create topic {topic.Name}{DescribeSkippedSize(topic.EnablePartitioning)}"));
            }
            else if (existingTopic!.DefaultMessageTtl != topic.DefaultMessageTimeToLive ||
                     (topic.EnableBatchedOperations.HasValue && existingTopic.EnableBatchedOperations != topic.EnableBatchedOperations))
            {
                actions.Add(new TopologyImportAction(TopologyImportActionType.UpdateTopic, topic.Name, $"Update topic {topic.Name}"));
            }
            else
            {
                actions.Add(new TopologyImportAction(TopologyImportActionType.Skip, topic.Name, $"Topic {topic.Name} already matches"));
            }

            var existingSubscriptions = topicExists
                ? (await operations.GetSubscriptionsAsync(topic.Name, ct)).ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, SubscriptionInfo>(StringComparer.OrdinalIgnoreCase);

            foreach (var subscription in topic.Subscriptions.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                var subscriptionPath = $"{topic.Name}/{subscription.Name}";
                var subscriptionExists = existingSubscriptions.TryGetValue(subscription.Name, out var existingSubscription);
                if (!subscriptionExists)
                {
                    actions.Add(new TopologyImportAction(TopologyImportActionType.CreateSubscription, subscriptionPath, $"Create subscription {subscriptionPath}"));
                }
                else if (SubscriptionNeedsUpdate(existingSubscription!, subscription))
                {
                    actions.Add(new TopologyImportAction(TopologyImportActionType.UpdateSubscription, subscriptionPath, $"Update subscription {subscriptionPath}"));
                }
                else
                {
                    actions.Add(new TopologyImportAction(TopologyImportActionType.Skip, subscriptionPath, $"Subscription {subscriptionPath} already matches"));
                }

                var existingRules = subscriptionExists
                    ? (await operations.GetSubscriptionRulesAsync(topic.Name, subscription.Name, ct)).ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, SubscriptionRuleInfo>(StringComparer.OrdinalIgnoreCase);

                foreach (var rule in subscription.Rules.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var rulePath = $"{subscriptionPath}/{rule.Name}";
                    actions.Add(existingRules.ContainsKey(rule.Name)
                        ? new TopologyImportAction(TopologyImportActionType.Skip, rulePath, $"Rule {rulePath} already exists")
                        : new TopologyImportAction(TopologyImportActionType.CreateRule, rulePath, $"Create rule {rulePath}"));
                }
            }
        }

        return new TopologyImportPlan(actions);
    }

    /// <inheritdoc />
    public async Task ApplyImportPlanAsync(
        IServiceBusOperations operations,
        NamespaceTopologyDocument document,
        TopologyImportPlan plan,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(plan);

        foreach (var action in plan.Actions.Where(a => a.ActionType != TopologyImportActionType.Skip))
        {
            switch (action.ActionType)
            {
                case TopologyImportActionType.CreateQueue:
                    await operations.CreateQueueAsync(ToQueueCreationOptions(document.Queues.Single(q => q.Name == action.EntityPath)), ct);
                    break;
                case TopologyImportActionType.UpdateQueue:
                    await operations.UpdateQueueAsync(action.EntityPath, ToQueueUpdateOptions(document.Queues.Single(q => q.Name == action.EntityPath)), ct);
                    break;
                case TopologyImportActionType.CreateTopic:
                    await operations.CreateTopicAsync(ToTopicCreationOptions(document.Topics.Single(t => t.Name == action.EntityPath)), ct);
                    break;
                case TopologyImportActionType.UpdateTopic:
                    await operations.UpdateTopicAsync(action.EntityPath, ToTopicUpdateOptions(document.Topics.Single(t => t.Name == action.EntityPath)), ct);
                    break;
                case TopologyImportActionType.CreateSubscription:
                    {
                        var (topic, subscription) = FindSubscription(document, action.EntityPath);
                        await operations.CreateSubscriptionAsync(topic.Name, new SubscriptionCreationOptions(subscription.Name, subscription.RequiresSession), ct);
                        // Service Bus adds a match-all $Default rule to every new subscription. Remove it so the
                        // subscription ends up with exactly the document's rules; the plan recreates $Default if listed.
                        await operations.DeleteSubscriptionRuleAsync(topic.Name, subscription.Name, DefaultRuleName, ct);
                        await operations.UpdateSubscriptionAsync(topic.Name, subscription.Name, ToSubscriptionUpdateOptions(subscription), ct);
                        break;
                    }
                case TopologyImportActionType.UpdateSubscription:
                    {
                        var (topic, subscription) = FindSubscription(document, action.EntityPath);
                        await operations.UpdateSubscriptionAsync(topic.Name, subscription.Name, ToSubscriptionUpdateOptions(subscription), ct);
                        break;
                    }
                case TopologyImportActionType.CreateRule:
                    {
                        var (topic, subscription, rule) = FindRule(document, action.EntityPath);
                        await operations.CreateSubscriptionRuleAsync(topic.Name, subscription.Name, ToRuleCreationOptions(rule), ct);
                        break;
                    }
                default:
                    throw new InvalidOperationException($"Unsupported topology import action '{action.ActionType}'.");
            }
        }
    }

    private const string DefaultRuleName = "$Default";

    private static bool QueueNeedsUpdate(QueueInfo existing, QueueTopology desired) =>
        existing.DefaultMessageTtl != desired.DefaultMessageTimeToLive ||
        existing.LockDuration != desired.LockDuration ||
        (desired.MaxDeliveryCount.HasValue && existing.MaxDeliveryCount != desired.MaxDeliveryCount) ||
        (desired.DeadLetteringOnMessageExpiration.HasValue &&
         existing.DeadLetteringOnMessageExpiration != desired.DeadLetteringOnMessageExpiration) ||
        (desired.EnableBatchedOperations.HasValue && existing.EnableBatchedOperations != desired.EnableBatchedOperations);

    // shortcut: partitioned entities keep the default size, because Standard reports 16 times the size
    // it accepts on create. Export the real value once the namespace tier is known here.
    private static long? ExportMaxSize(long? maxSizeInMegabytes, bool? enablePartitioning) =>
        enablePartitioning == true ? null : maxSizeInMegabytes;

    private static string DescribeSkippedForwarding(QueueTopology queue) =>
        string.IsNullOrWhiteSpace(queue.ForwardTo) && string.IsNullOrWhiteSpace(queue.ForwardDeadLetteredMessagesTo)
            ? string.Empty
            : " (auto-forwarding is not copied, set it up yourself)";

    private static string DescribeSkippedSize(bool? enablePartitioning) =>
        enablePartitioning == true ? " (partitioned: maximum size is not copied, the default is used)" : string.Empty;

    private static bool SubscriptionNeedsUpdate(SubscriptionInfo existing, SubscriptionTopology desired) =>
        existing.LockDuration != desired.LockDuration ||
        existing.MaxDeliveryCount != desired.MaxDeliveryCount ||
        existing.DefaultMessageTimeToLive != desired.DefaultMessageTimeToLive ||
        existing.AutoDeleteOnIdle != desired.AutoDeleteOnIdle ||
        !string.Equals(existing.ForwardTo, desired.ForwardTo, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(existing.ForwardDeadLetteredMessagesTo, desired.ForwardDeadLetteredMessagesTo, StringComparison.OrdinalIgnoreCase) ||
        existing.EnableBatchedOperations != desired.EnableBatchedOperations ||
        existing.DeadLetteringOnMessageExpiration != desired.DeadLetteringOnMessageExpiration;

    private static QueueCreationOptions ToQueueCreationOptions(QueueTopology queue) => new(
        queue.Name,
        queue.RequiresSession,
        queue.DefaultMessageTimeToLive,
        queue.LockDuration,
        queue.DuplicateDetectionHistoryTimeWindow,
        queue.MaxSizeInMegabytes,
        queue.EnablePartitioning,
        queue.EnableBatchedOperations,
        queue.MaxDeliveryCount,
        queue.DeadLetteringOnMessageExpiration);

    private static QueueUpdateOptions ToQueueUpdateOptions(QueueTopology queue) => new(
        queue.LockDuration,
        queue.DefaultMessageTimeToLive,
        queue.DeadLetteringOnMessageExpiration,
        queue.EnableBatchedOperations,
        queue.MaxDeliveryCount);

    private static TopicCreationOptions ToTopicCreationOptions(TopicTopology topic) => new(
        topic.Name,
        topic.DefaultMessageTimeToLive,
        topic.DuplicateDetectionHistoryTimeWindow,
        topic.MaxSizeInMegabytes,
        topic.EnablePartitioning,
        topic.EnableBatchedOperations);

    private static TopicUpdateOptions ToTopicUpdateOptions(TopicTopology topic) => new(
        topic.DefaultMessageTimeToLive,
        topic.EnableBatchedOperations);

    private static SubscriptionUpdateOptions ToSubscriptionUpdateOptions(SubscriptionTopology subscription) => new(
        subscription.LockDuration,
        subscription.MaxDeliveryCount,
        subscription.DefaultMessageTimeToLive,
        subscription.AutoDeleteOnIdle,
        subscription.ForwardTo,
        subscription.ForwardDeadLetteredMessagesTo,
        subscription.EnableBatchedOperations,
        subscription.DeadLetteringOnMessageExpiration);

    private static SubscriptionRuleCreationOptions ToRuleCreationOptions(RuleTopology rule) => new(
        rule.Name,
        rule.SqlExpression,
        rule.FilterType,
        rule.ActionExpression,
        rule.CorrelationProperties,
        rule.TypedCorrelationProperties);

    private static (TopicTopology Topic, SubscriptionTopology Subscription) FindSubscription(NamespaceTopologyDocument document, string path)
    {
        var parts = path.Split('/', 2);
        var topic = document.Topics.Single(t => t.Name == parts[0]);
        return (topic, topic.Subscriptions.Single(s => s.Name == parts[1]));
    }

    private static (TopicTopology Topic, SubscriptionTopology Subscription, RuleTopology Rule) FindRule(NamespaceTopologyDocument document, string path)
    {
        var parts = path.Split('/', 3);
        var topic = document.Topics.Single(t => t.Name == parts[0]);
        var subscription = topic.Subscriptions.Single(s => s.Name == parts[1]);
        return (topic, subscription, subscription.Rules.Single(r => r.Name == parts[2]));
    }
}
