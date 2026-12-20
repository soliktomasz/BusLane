namespace BusLane.Tests.Services.Monitoring;

using System.Collections.Concurrent;
using BusLane.Models;
using BusLane.Services.Monitoring;
using FluentAssertions;

public class AlertServiceTests
{
    private readonly AlertService _sut;
    private readonly string _rulesPath = Path.Combine(Path.GetTempPath(), $"alert-rules-{Guid.NewGuid():N}.json");
    private readonly string _historyPath = Path.Combine(Path.GetTempPath(), $"alert-history-{Guid.NewGuid():N}.json");
    private readonly DateTimeOffset _now = new(2026, 3, 7, 10, 0, 0, TimeSpan.Zero);

    public AlertServiceTests()
    {
        _sut = new AlertService(_rulesPath, _historyPath, nowProvider: () => _now);
        
        // Clear any loaded/default rules for clean tests
        foreach (var rule in _sut.Rules.ToList())
        {
            _sut.RemoveRule(rule.Id);
        }
    }

    #region Rule Management Tests

    [Fact]
    public void AddRule_WithValidRule_AddsToRulesList()
    {
        // Arrange
        var rule = CreateTestRule();

        // Act
        _sut.AddRule(rule);

        // Assert
        _sut.Rules.Should().Contain(r => r.Id == rule.Id);
    }

    [Fact]
    public void UpdateRule_KeepsRuleAddedByAnotherProcessSharingTheFile()
    {
        // Arrange: desktop app and buslane-mcp each hold their own AlertService over one rules file
        var desktopRule = CreateTestRule("Desktop rule");
        _sut.AddRule(desktopRule);
        var mcpService = new AlertService(_rulesPath, _historyPath, nowProvider: () => _now);
        var mcpRule = CreateTestRule("MCP rule");
        mcpService.AddRule(mcpRule);

        // Act: the desktop changes its own rule without restarting
        _sut.SetRuleEnabled(desktopRule.Id, false);

        // Assert
        new AlertService(_rulesPath, _historyPath).Rules.Select(r => r.Id)
            .Should().BeEquivalentTo([desktopRule.Id, mcpRule.Id]);
    }

    [Fact]
    public void AddRule_RaisesAlertsChangedEvent()
    {
        // Arrange
        var eventRaised = false;
        _sut.AlertsChanged += (_, _) => eventRaised = true;
        var rule = CreateTestRule();

        // Act
        _sut.AddRule(rule);

        // Assert
        eventRaised.Should().BeTrue();
    }

    [Fact]
    public void RemoveRule_WithExistingRule_RemovesFromList()
    {
        // Arrange
        var rule = CreateTestRule();
        _sut.AddRule(rule);

        // Act
        _sut.RemoveRule(rule.Id);

        // Assert
        _sut.Rules.Should().NotContain(r => r.Id == rule.Id);
    }

    [Fact]
    public void UpdateRule_WithExistingRule_UpdatesRule()
    {
        // Arrange
        var rule = CreateTestRule("Original Name");
        _sut.AddRule(rule);
        var updatedRule = rule with { Name = "Updated Name" };

        // Act
        _sut.UpdateRule(updatedRule);

        // Assert
        _sut.Rules.Should().Contain(r => r.Name == "Updated Name");
        _sut.Rules.Should().NotContain(r => r.Name == "Original Name");
    }

    [Fact]
    public void SetRuleEnabled_ToggleEnabledState()
    {
        // Arrange
        var rule = CreateTestRule(isEnabled: true);
        _sut.AddRule(rule);

        // Act
        _sut.SetRuleEnabled(rule.Id, false);

        // Assert
        _sut.Rules.First(r => r.Id == rule.Id).IsEnabled.Should().BeFalse();
    }

    #endregion

    #region Alert Evaluation Tests

    [Fact]
    public void AlertService_UsesThreadSafeCooldownTimestampStore()
    {
        // Arrange
        var field = typeof(AlertService).GetField("_lastTriggeredAtByKey",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        // Act
        var value = field?.GetValue(_sut);

        // Assert
        value.Should().BeOfType<ConcurrentDictionary<string, DateTimeOffset>>();
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithQueueExceedingThreshold_TriggersAlert()
    {
        // Arrange
        var rule = new AlertRule(
            Guid.NewGuid().ToString(),
            "High Dead Letter",
            AlertType.DeadLetterThreshold,
            AlertSeverity.Warning,
            10, // threshold
            true
        );
        _sut.AddRule(rule);

        var queues = new[]
        {
            CreateQueueInfo("test-queue", deadLetterCount: 15)
        };

        // Act
        var alerts = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        alerts.Should().ContainSingle()
            .Which.Should().Match<AlertEvent>(a => 
                a.EntityName == "test-queue" && 
                a.CurrentValue == 15);
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithQueueBelowThreshold_DoesNotTriggerAlert()
    {
        // Arrange
        var rule = new AlertRule(
            Guid.NewGuid().ToString(),
            "High Dead Letter",
            AlertType.DeadLetterThreshold,
            AlertSeverity.Warning,
            100, // threshold
            true
        );
        _sut.AddRule(rule);

        var queues = new[]
        {
            CreateQueueInfo("test-queue", deadLetterCount: 50)
        };

        // Act
        var alerts = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithMessageCountThreshold_EvaluatesCorrectly()
    {
        // Arrange
        var rule = new AlertRule(
            Guid.NewGuid().ToString(),
            "High Message Count",
            AlertType.MessageCountThreshold,
            AlertSeverity.Warning,
            100,
            true
        );
        _sut.AddRule(rule);

        var queues = new[]
        {
            CreateQueueInfo("test-queue", activeMessageCount: 150)
        };

        // Act
        var alerts = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        alerts.Should().ContainSingle()
            .Which.CurrentValue.Should().Be(150);
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithQueueSizeThreshold_EvaluatesCorrectly()
    {
        // Arrange
        var rule = new AlertRule(
            Guid.NewGuid().ToString(),
            "Large Queue Size",
            AlertType.QueueSizeThreshold,
            AlertSeverity.Warning,
            1000,
            true
        );
        _sut.AddRule(rule);

        var queues = new[]
        {
            CreateQueueInfo("test-queue", sizeInBytes: 2000)
        };

        // Act
        var alerts = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        alerts.Should().ContainSingle();
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithDisabledRule_DoesNotEvaluate()
    {
        // Arrange
        var rule = new AlertRule(
            Guid.NewGuid().ToString(),
            "Disabled Rule",
            AlertType.DeadLetterThreshold,
            AlertSeverity.Warning,
            10,
            IsEnabled: false
        );
        _sut.AddRule(rule);

        var queues = new[]
        {
            CreateQueueInfo("test-queue", deadLetterCount: 100)
        };

        // Act
        var alerts = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithSubscription_TriggersAlert()
    {
        // Arrange
        var rule = new AlertRule(
            Guid.NewGuid().ToString(),
            "Subscription Alert",
            AlertType.DeadLetterThreshold,
            AlertSeverity.Warning,
            5,
            true
        );
        _sut.AddRule(rule);

        var subscriptions = new[]
        {
            CreateSubscriptionInfo("test-topic", "test-sub", deadLetterCount: 10)
        };

        // Act
        var alerts = await _sut.EvaluateAlertsAsync(Enumerable.Empty<QueueInfo>(), subscriptions);

        // Assert
        alerts.Should().ContainSingle()
            .Which.EntityName.Should().Be("test-topic/test-sub");
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithEntityPattern_FiltersCorrectly()
    {
        // Arrange
        var rule = new AlertRule(
            Guid.NewGuid().ToString(),
            "Filtered Alert",
            AlertType.DeadLetterThreshold,
            AlertSeverity.Warning,
            5,
            true,
            EntityPattern: "prod-.*" // Only match queues starting with "prod-"
        );
        _sut.AddRule(rule);

        var queues = new[]
        {
            CreateQueueInfo("prod-queue1", deadLetterCount: 10),
            CreateQueueInfo("dev-queue1", deadLetterCount: 10)
        };

        // Act
        var alerts = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        alerts.Should().ContainSingle()
            .Which.EntityName.Should().Be("prod-queue1");
    }

    [Fact]
    public async Task EvaluateAlertsAsync_DoesNotTriggerDuplicateAlerts()
    {
        // Arrange
        var rule = CreateTestRule(threshold: 10);
        _sut.AddRule(rule);
        var queues = new[] { CreateQueueInfo("test-queue", deadLetterCount: 20) };

        // Act - Evaluate twice
        await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());
        var secondAlerts = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert - Second evaluation should not produce new alerts
        secondAlerts.Should().BeEmpty();
        _sut.ActiveAlerts.Should().HaveCount(1);
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WhenProblemReturnsAfterRecovery_TriggersAgain()
    {
        _sut.AddRule(CreateTestRule(threshold: 10));

        await _sut.EvaluateAlertsAsync([CreateQueue(50)], []);
        await _sut.EvaluateAlertsAsync([CreateQueue(0)], []);
        var again = await _sut.EvaluateAlertsAsync([CreateQueue(50)], []);

        again.Should().ContainSingle();
        _sut.ActiveAlerts.Should().ContainSingle("the older entry for the same problem is replaced");
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithSameQueueNameInTwoNamespaces_TriggersForBoth()
    {
        _sut.AddRule(CreateTestRule(threshold: 10));

        var first = await _sut.EvaluateAlertsAsync([CreateQueue(50)], [], "dev");
        var second = await _sut.EvaluateAlertsAsync([CreateQueue(50)], [], "prod");
        var repeated = await _sut.EvaluateAlertsAsync([CreateQueue(50)], [], "dev");

        first.Should().ContainSingle();
        second.Should().ContainSingle();
        repeated.Should().BeEmpty();
    }

    [Fact]
    public void AddRule_WhenRulesFileIsDamaged_KeepsACopyOfIt()
    {
        var directory = Directory.CreateTempSubdirectory("BusLane-AlertServiceTests-");
        try
        {
            var path = Path.Combine(directory.FullName, "rules.json");
            File.WriteAllText(path, "{damaged");

            new AlertService(path, Path.Combine(directory.FullName, "history.json")).AddRule(CreateTestRule());

            File.ReadAllText(directory.GetFiles("rules.json.*.bak").Single().FullName).Should().Be("{damaged");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static QueueInfo CreateQueue(long deadLetters) =>
        new("orders", deadLetters, 0, deadLetters, 0, 0, null, false, TimeSpan.FromDays(14), TimeSpan.FromMinutes(1));

    [Fact]
    public async Task EvaluateAlertsAsync_RaisesAlertTriggeredEvent()
    {
        // Arrange
        AlertEvent? triggeredAlert = null;
        _sut.AlertTriggered += (_, alert) => triggeredAlert = alert;
        
        var rule = CreateTestRule(threshold: 10);
        _sut.AddRule(rule);
        var queues = new[] { CreateQueueInfo("test-queue", deadLetterCount: 20) };

        // Act
        await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        triggeredAlert.Should().NotBeNull();
        triggeredAlert!.EntityName.Should().Be("test-queue");
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithCooldown_SuppressesDuplicateTriggerAndAddsHistory()
    {
        // Arrange
        var rule = CreateTestRule(threshold: 10) with { Cooldown = TimeSpan.FromMinutes(30) };
        _sut.AddRule(rule);
        var queues = new[] { CreateQueueInfo("test-queue", deadLetterCount: 20) };

        // Act
        await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());
        var suppressed = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        suppressed.Should().BeEmpty();
        _sut.History.Should().Contain(h =>
            h.EntityName == "test-queue" &&
            h.Status == AlertHistoryStatus.Suppressed &&
            h.Reason == AlertSuppressionReason.Cooldown);
    }

    [Fact]
    public async Task EvaluateAlertsAsync_DuringQuietHours_DoesNotTriggerAndStoresSuppressionHistory()
    {
        // Arrange
        var quietService = new AlertService(
            _rulesPath,
            _historyPath,
            nowProvider: () => new DateTimeOffset(new DateTime(2026, 3, 7, 22, 0, 0, DateTimeKind.Local)));
        var rule = CreateTestRule(threshold: 10) with
        {
            QuietHours = new QuietHoursWindow(21, 6)
        };
        quietService.AddRule(rule);

        // Act
        var alerts = await quietService.EvaluateAlertsAsync(
            [CreateQueueInfo("night-queue", deadLetterCount: 50)],
            Enumerable.Empty<SubscriptionInfo>());

        // Assert
        alerts.Should().BeEmpty();
        quietService.History.Should().ContainSingle(h =>
            h.EntityName == "night-queue" &&
            h.Reason == AlertSuppressionReason.QuietHours);
    }

    [Fact]
    public async Task EvaluateAlertsAsync_QuietHours_UseLocalTime()
    {
        // Arrange - 23:00 local; the window covers only the 23:00 local hour
        var quietService = new AlertService(
            _rulesPath,
            _historyPath,
            nowProvider: () => new DateTimeOffset(new DateTime(2026, 3, 7, 23, 0, 0, DateTimeKind.Local)).ToUniversalTime());
        quietService.AddRule(CreateTestRule(threshold: 10) with { QuietHours = new QuietHoursWindow(23, 0) });

        // Act
        var alerts = await quietService.EvaluateAlertsAsync(
            [CreateQueueInfo("night-queue", deadLetterCount: 50)],
            Enumerable.Empty<SubscriptionInfo>());

        // Assert
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task EvaluateAlertsAsync_RepeatedSuppression_RecordsOneEntryPerStreak()
    {
        // Arrange - quiet all day
        _sut.AddRule(CreateTestRule(threshold: 10) with { QuietHours = new QuietHoursWindow(0, 0) });
        var overThreshold = new[] { CreateQueueInfo("busy-queue", deadLetterCount: 50) };
        var belowThreshold = new[] { CreateQueueInfo("busy-queue", deadLetterCount: 0) };

        // Act - five ticks over, one below, one over again
        for (var tick = 0; tick < 5; tick++)
        {
            await _sut.EvaluateAlertsAsync(overThreshold, Enumerable.Empty<SubscriptionInfo>());
        }
        await _sut.EvaluateAlertsAsync(belowThreshold, Enumerable.Empty<SubscriptionInfo>());
        await _sut.EvaluateAlertsAsync(overThreshold, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        _sut.History.Count(h => h.Status == AlertHistoryStatus.Suppressed).Should().Be(2);
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WhenHistoryExceedsLimit_KeepsNewestThousandEntries()
    {
        // Arrange
        _sut.AddRule(CreateTestRule(threshold: 1));
        var queues = Enumerable.Range(1, 1005)
            .Select(index => CreateQueueInfo($"queue-{index}", deadLetterCount: 5))
            .ToArray();

        // Act
        await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert
        _sut.History.Should().HaveCount(1000);
        _sut.History.Last().EntityName.Should().Be("queue-1005");
        new AlertService(_rulesPath, _historyPath).History.Should().HaveCount(1000);
    }

    [Fact]
    public async Task EvaluateAlertsAsync_WithMultipleSuppressedAlerts_PersistsHistoryOnceAtEndOfPass()
    {
        // Arrange
        var rulesPath = Path.Combine(Path.GetTempPath(), $"alert-rules-{Guid.NewGuid():N}.json");
        var historyPath = Path.Combine(Path.GetTempPath(), $"alert-history-{Guid.NewGuid():N}.json");
        var quietService = new AlertService(
            rulesPath,
            historyPath,
            nowProvider: () => new DateTimeOffset(new DateTime(2026, 3, 7, 22, 0, 0, DateTimeKind.Local)));
        var rule = CreateTestRule(threshold: 10) with
        {
            QuietHours = new QuietHoursWindow(21, 6)
        };
        quietService.AddRule(rule);

        var queues = Enumerable.Range(1, 250)
            .Select(index => CreateQueueInfo($"night-queue-{index}", deadLetterCount: 50))
            .ToArray();

        using var cts = new CancellationTokenSource();
        var protectFileTask = Task.Run(async () =>
        {
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    if (File.Exists(historyPath))
                    {
                        SetFileReadOnly(historyPath);
                        return;
                    }

                    await Task.Delay(1, cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        // Act
        var alerts = await quietService.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());
        cts.Cancel();
        await Task.WhenAny(protectFileTask, Task.Delay(250));

        var reloadedService = new AlertService(rulesPath, historyPath);

        // Assert
        alerts.Should().BeEmpty();
        reloadedService.History.Should().HaveCount(queues.Length);
        reloadedService.History.Should().OnlyContain(h => h.Reason == AlertSuppressionReason.QuietHours);
    }

    #endregion

    #region Alert Acknowledgement Tests

    [Fact]
    public async Task AcknowledgeAlert_SetsIsAcknowledgedFlag()
    {
        // Arrange
        var rule = CreateTestRule(threshold: 10);
        _sut.AddRule(rule);
        var queues = new[] { CreateQueueInfo("test-queue", deadLetterCount: 20) };
        await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());
        var alertId = _sut.ActiveAlerts.First().Id;

        // Act
        _sut.AcknowledgeAlert(alertId);

        // Assert
        _sut.ActiveAlerts.First(a => a.Id == alertId).IsAcknowledged.Should().BeTrue();
    }

    [Fact]
    public async Task AcknowledgeAlert_AllowsSameAlertToTriggerAgain()
    {
        // Arrange
        var rule = CreateTestRule(threshold: 10);
        _sut.AddRule(rule);
        var queues = new[] { CreateQueueInfo("test-queue", deadLetterCount: 20) };
        await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());
        var alertId = _sut.ActiveAlerts.First().Id;

        // Act
        _sut.AcknowledgeAlert(alertId);
        var newAlerts = await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());

        // Assert - Should trigger again after acknowledgement
        newAlerts.Should().ContainSingle();
    }

    [Fact]
    public async Task ClearAcknowledgedAlerts_RemovesOnlyAcknowledgedAlerts()
    {
        // Arrange
        var rule = CreateTestRule(threshold: 10);
        _sut.AddRule(rule);
        var queues = new[]
        {
            CreateQueueInfo("queue1", deadLetterCount: 20),
            CreateQueueInfo("queue2", deadLetterCount: 20)
        };
        await _sut.EvaluateAlertsAsync(queues, Enumerable.Empty<SubscriptionInfo>());
        
        // Acknowledge only the first alert
        var firstAlertId = _sut.ActiveAlerts.First().Id;
        _sut.AcknowledgeAlert(firstAlertId);

        // Act
        _sut.ClearAcknowledgedAlerts();

        // Assert
        _sut.ActiveAlerts.Should().ContainSingle()
            .Which.IsAcknowledged.Should().BeFalse();
    }

    #endregion

    #region Test Rule Tests

    [Fact]
    public void TestRule_CreatesTestAlert()
    {
        // Arrange
        var rule = CreateTestRule();

        // Act
        _sut.TestRule(rule);

        // Assert
        _sut.ActiveAlerts.Should().ContainSingle()
            .Which.Should().Match<AlertEvent>(a => 
                a.EntityType == "Test" && 
                a.EntityName == "[Test Entity]");
    }

    [Fact]
    public void TestRule_RaisesAlertTriggeredEvent()
    {
        // Arrange
        AlertEvent? triggeredAlert = null;
        _sut.AlertTriggered += (_, alert) => triggeredAlert = alert;
        var rule = CreateTestRule();

        // Act
        _sut.TestRule(rule);

        // Assert
        triggeredAlert.Should().NotBeNull();
    }

    #endregion

    [Fact]
    public async Task EvaluateAlertsAsync_WhenQueueAndSubscriptionShareAName_AlertsOnce()
    {
        _sut.AddRule(CreateTestRule(threshold: 10));
        QueueInfo[] queues = [CreateQueueInfo("events/processor", deadLetterCount: 50)];
        SubscriptionInfo[] subscriptions = [CreateSubscriptionInfo("events", "processor")];

        (await _sut.EvaluateAlertsAsync(queues, subscriptions)).Should().ContainSingle();
        (await _sut.EvaluateAlertsAsync(queues, subscriptions)).Should().BeEmpty();
    }

    #region Helper Methods

    private static AlertRule CreateTestRule(
        string name = "Test Rule",
        double threshold = 10,
        bool isEnabled = true,
        string? entityPattern = null)
    {
        return new AlertRule(
            Guid.NewGuid().ToString(),
            name,
            AlertType.DeadLetterThreshold,
            AlertSeverity.Warning,
            threshold,
            isEnabled,
            entityPattern
        );
    }

    private static QueueInfo CreateQueueInfo(
        string name,
        long activeMessageCount = 0,
        long deadLetterCount = 0,
        long sizeInBytes = 0)
    {
        return new QueueInfo(
            name,
            MessageCount: activeMessageCount + deadLetterCount,
            ActiveMessageCount: activeMessageCount,
            DeadLetterCount: deadLetterCount,
            ScheduledCount: 0,
            SizeInBytes: sizeInBytes,
            AccessedAt: DateTimeOffset.UtcNow,
            RequiresSession: false,
            DefaultMessageTtl: TimeSpan.FromDays(14),
            LockDuration: TimeSpan.FromSeconds(30)
        );
    }

    private static SubscriptionInfo CreateSubscriptionInfo(
        string topicName,
        string subscriptionName,
        long activeMessageCount = 0,
        long deadLetterCount = 0)
    {
        return new SubscriptionInfo(
            subscriptionName,
            topicName,
            MessageCount: activeMessageCount + deadLetterCount,
            ActiveMessageCount: activeMessageCount,
            DeadLetterCount: deadLetterCount,
            AccessedAt: DateTimeOffset.UtcNow,
            RequiresSession: false
        );
    }

    private static void SetFileReadOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            new FileInfo(path).IsReadOnly = true;
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead);
    }

    #endregion
}
