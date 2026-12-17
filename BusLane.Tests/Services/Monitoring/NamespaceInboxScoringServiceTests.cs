namespace BusLane.Tests.Services.Monitoring;

using BusLane.Models;
using BusLane.Models.Dashboard;
using BusLane.Services.Monitoring;
using FluentAssertions;

public class NamespaceInboxScoringServiceTests
{
    [Fact]
    public void Rank_WhenDeadLetterCountIsHigher_RanksEntityFirst()
    {
        // Arrange
        var sut = new NamespaceInboxScoringService();

        var queues = new[]
        {
            CreateQueueInfo("smaller-queue", activeMessageCount: 20, deadLetterCount: 10),
            CreateQueueInfo("larger-queue", activeMessageCount: 20, deadLetterCount: 25)
        };

        // Act
        var rankedItems = sut.Rank(queues, [], []);

        // Assert
        rankedItems.Select(item => item.EntityName).Should().ContainInOrder("larger-queue", "smaller-queue");
        rankedItems[0].Reasons.Should().Contain(reason => reason.Contains("Dead-letter", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Rank_WhenEntityHasUnacknowledgedAlerts_IncreasesScoreAndAddsReason()
    {
        // Arrange
        var activeAlerts = new[]
        {
            CreateAlert("alert-queue", isAcknowledged: false),
            CreateAlert("alert-queue", isAcknowledged: false)
        };

        var sut = new NamespaceInboxScoringService();

        // Act
        var rankedItem = sut.Rank([CreateQueueInfo("alert-queue", activeMessageCount: 5, deadLetterCount: 3)], [], activeAlerts).Single();

        // Assert
        rankedItem.ActiveAlertCount.Should().Be(2);
        rankedItem.Score.Should().BeGreaterThan(0);
        rankedItem.Reasons.Should().Contain(reason => reason.Contains("2 active alerts", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Rank_WhenQueueHasScheduledMessages_ScheduledPressureOnlyAffectsQueues()
    {
        // Arrange
        var sut = new NamespaceInboxScoringService();

        var queues = new[]
        {
            CreateQueueInfo("queue-with-scheduled", activeMessageCount: 5, deadLetterCount: 0, scheduledCount: 100)
        };

        var subscriptions = new[]
        {
            CreateSubscriptionInfo("topic-a", "sub-a", activeMessageCount: 5, deadLetterCount: 0)
        };

        // Act
        var rankedItems = sut.Rank(queues, subscriptions, []);

        // Assert
        rankedItems[0].EntityName.Should().Be("queue-with-scheduled");
        rankedItems[0].Reasons.Should().Contain(reason => reason.Contains("Scheduled", StringComparison.OrdinalIgnoreCase));
        rankedItems.Single(item => item.EntityType == EntityType.Subscription).Reasons.Should().NotContain(reason => reason.Contains("Scheduled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Rank_ReturnsItemsInDescendingScoreOrder()
    {
        // Arrange
        var sut = new NamespaceInboxScoringService();

        var queues = new[]
        {
            CreateQueueInfo("low", activeMessageCount: 5, deadLetterCount: 1),
            CreateQueueInfo("medium", activeMessageCount: 10, deadLetterCount: 5),
            CreateQueueInfo("high", activeMessageCount: 50, deadLetterCount: 15)
        };

        // Act
        var rankedItems = sut.Rank(queues, [], []);

        // Assert
        rankedItems.Select(item => item.Score).Should().BeInDescendingOrder();
        rankedItems.Select(item => item.EntityName).Should().ContainInOrder("high", "medium", "low");
    }

    private static QueueInfo CreateQueueInfo(
        string name,
        long activeMessageCount,
        long deadLetterCount,
        long scheduledCount = 0)
    {
        return new QueueInfo(
            name,
            MessageCount: activeMessageCount + deadLetterCount + scheduledCount,
            ActiveMessageCount: activeMessageCount,
            DeadLetterCount: deadLetterCount,
            ScheduledCount: scheduledCount,
            SizeInBytes: 0,
            AccessedAt: DateTimeOffset.UtcNow,
            RequiresSession: false,
            DefaultMessageTtl: TimeSpan.FromDays(14),
            LockDuration: TimeSpan.FromMinutes(1));
    }

    private static SubscriptionInfo CreateSubscriptionInfo(
        string topicName,
        string subscriptionName,
        long activeMessageCount,
        long deadLetterCount)
    {
        return new SubscriptionInfo(
            subscriptionName,
            topicName,
            MessageCount: activeMessageCount + deadLetterCount,
            ActiveMessageCount: activeMessageCount,
            DeadLetterCount: deadLetterCount,
            AccessedAt: DateTimeOffset.UtcNow,
            RequiresSession: false);
    }

    private static AlertEvent CreateAlert(string entityName, bool isAcknowledged)
    {
        return new AlertEvent(
            Guid.NewGuid().ToString(),
            new AlertRule(
                Guid.NewGuid().ToString(),
                "High dead letters",
                AlertType.DeadLetterThreshold,
                AlertSeverity.Warning,
                Threshold: 10),
            entityName,
            "Queue",
            CurrentValue: 25,
            TriggeredAt: DateTimeOffset.UtcNow,
            IsAcknowledged: isAcknowledged);
    }
}
