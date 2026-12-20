namespace BusLane.Services.Monitoring;

using BusLane.Models;
using BusLane.Models.Dashboard;

/// <summary>
/// Calculates a simple explainable priority score for namespace inbox entities.
/// </summary>
public class NamespaceInboxScoringService : INamespaceInboxScoringService
{
    public IReadOnlyList<NamespaceInboxItem> Rank(
        IEnumerable<QueueInfo> queues,
        IEnumerable<SubscriptionInfo> subscriptions,
        IEnumerable<AlertEvent> activeAlerts)
    {
        var unacknowledgedAlerts = activeAlerts
            .Where(alert => !alert.IsAcknowledged)
            .GroupBy(alert => alert.EntityName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var items = new List<NamespaceInboxItem>();

        foreach (var queue in queues)
        {
            items.Add(CreateQueueItem(queue, unacknowledgedAlerts));
        }

        foreach (var subscription in subscriptions)
        {
            items.Add(CreateSubscriptionItem(subscription, unacknowledgedAlerts));
        }

        return items
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.EntityName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private NamespaceInboxItem CreateQueueItem(
        QueueInfo queue,
        IReadOnlyDictionary<string, int> unacknowledgedAlerts)
    {
        var reasons = new List<string>();
        var activeAlertCount = unacknowledgedAlerts.GetValueOrDefault(queue.Name, 0);

        double score = queue.DeadLetterCount * 3;

        if (queue.ScheduledCount > 0)
        {
            score += queue.ScheduledCount * 0.5;
            reasons.Add($"Scheduled backlog at {queue.ScheduledCount}");
        }

        if (activeAlertCount > 0)
        {
            score += activeAlertCount * 25;
            reasons.Add($"{activeAlertCount} active alerts");
        }

        if (reasons.Count == 0 && queue.DeadLetterCount > 0)
        {
            reasons.Add($"Dead-letter count at {queue.DeadLetterCount}");
        }

        return new NamespaceInboxItem(
            queue.Name,
            EntityType.Queue,
            TopicName: null,
            queue.RequiresSession,
            queue.ActiveMessageCount,
            queue.DeadLetterCount,
            queue.ScheduledCount,
            activeAlertCount,
            score,
            reasons);
    }

    private NamespaceInboxItem CreateSubscriptionItem(
        SubscriptionInfo subscription,
        IReadOnlyDictionary<string, int> unacknowledgedAlerts)
    {
        var entityName = $"{subscription.TopicName}/{subscription.Name}";
        var reasons = new List<string>();
        var activeAlertCount = unacknowledgedAlerts.GetValueOrDefault(entityName, 0);

        double score = subscription.DeadLetterCount * 3;

        if (activeAlertCount > 0)
        {
            score += activeAlertCount * 25;
            reasons.Add($"{activeAlertCount} active alerts");
        }

        if (reasons.Count == 0 && subscription.DeadLetterCount > 0)
        {
            reasons.Add($"Dead-letter count at {subscription.DeadLetterCount}");
        }

        return new NamespaceInboxItem(
            entityName,
            EntityType.Subscription,
            subscription.TopicName,
            subscription.RequiresSession,
            subscription.ActiveMessageCount,
            subscription.DeadLetterCount,
            ScheduledCount: 0,
            activeAlertCount,
            score,
            reasons);
    }
}
