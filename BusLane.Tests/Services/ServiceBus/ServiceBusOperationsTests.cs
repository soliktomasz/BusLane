namespace BusLane.Tests.Services.ServiceBus;

using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using BusLane.Models;
using BusLane.Services.ServiceBus;
using FluentAssertions;
using NSubstitute;
using Xunit;

public class ServiceBusOperationsTests
{
    [Fact]
    public void BuildCreateQueueOptions_WithAdvancedOptions_MapsSupportedSettings()
    {
        // Arrange
        var options = new QueueCreationOptions(
            "orders",
            RequiresSession: true,
            DefaultMessageTimeToLive: TimeSpan.FromDays(3),
            LockDuration: TimeSpan.FromSeconds(45),
            DuplicateDetectionHistoryTimeWindow: TimeSpan.FromMinutes(10),
            MaxSizeInMegabytes: 2048,
            EnablePartitioning: true,
            EnableBatchedOperations: false);

        // Act
        var sdkOptions = ServiceBusOperations.BuildCreateQueueOptions(options);

        // Assert
        sdkOptions.Name.Should().Be("orders");
        sdkOptions.RequiresSession.Should().BeTrue();
        sdkOptions.DefaultMessageTimeToLive.Should().Be(TimeSpan.FromDays(3));
        sdkOptions.LockDuration.Should().Be(TimeSpan.FromSeconds(45));
        sdkOptions.RequiresDuplicateDetection.Should().BeTrue();
        sdkOptions.DuplicateDetectionHistoryTimeWindow.Should().Be(TimeSpan.FromMinutes(10));
        sdkOptions.MaxSizeInMegabytes.Should().Be(2048);
        sdkOptions.EnablePartitioning.Should().BeTrue();
        sdkOptions.EnableBatchedOperations.Should().BeFalse();
    }

    [Fact]
    public void BuildCreateTopicOptions_WithAdvancedOptions_MapsSupportedSettings()
    {
        // Arrange
        var options = new TopicCreationOptions(
            "events",
            DefaultMessageTimeToLive: TimeSpan.FromDays(5),
            DuplicateDetectionHistoryTimeWindow: TimeSpan.FromMinutes(20),
            MaxSizeInMegabytes: 1024,
            EnablePartitioning: true,
            EnableBatchedOperations: false);

        // Act
        var sdkOptions = ServiceBusOperations.BuildCreateTopicOptions(options);

        // Assert
        sdkOptions.Name.Should().Be("events");
        sdkOptions.DefaultMessageTimeToLive.Should().Be(TimeSpan.FromDays(5));
        sdkOptions.RequiresDuplicateDetection.Should().BeTrue();
        sdkOptions.DuplicateDetectionHistoryTimeWindow.Should().Be(TimeSpan.FromMinutes(20));
        sdkOptions.MaxSizeInMegabytes.Should().Be(1024);
        sdkOptions.EnablePartitioning.Should().BeTrue();
        sdkOptions.EnableBatchedOperations.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void BuildCreateQueueOptions_WithBlankName_Throws(string queueName)
    {
        // Arrange
        var options = new QueueCreationOptions(queueName);

        // Act
        var act = () => ServiceBusOperations.BuildCreateQueueOptions(options);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("Name");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void BuildCreateTopicOptions_WithBlankName_Throws(string topicName)
    {
        // Arrange
        var options = new TopicCreationOptions(topicName);

        // Act
        var act = () => ServiceBusOperations.BuildCreateTopicOptions(options);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("Name");
    }

    [Fact]
    public void BuildCreateSubscriptionOptions_WithSessionOption_MapsTopicNameSubscriptionNameAndRequiresSession()
    {
        // Arrange
        var options = new SubscriptionCreationOptions("processor", RequiresSession: true);

        // Act
        var sdkOptions = ServiceBusOperations.BuildCreateSubscriptionOptions("orders-topic", options);

        // Assert
        sdkOptions.TopicName.Should().Be("orders-topic");
        sdkOptions.SubscriptionName.Should().Be("processor");
        sdkOptions.RequiresSession.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void BuildCreateSubscriptionOptions_WithBlankTopicName_Throws(string topicName)
    {
        // Arrange
        var options = new SubscriptionCreationOptions("processor");

        // Act
        var act = () => ServiceBusOperations.BuildCreateSubscriptionOptions(topicName, options);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("topicName");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void BuildCreateSubscriptionOptions_WithBlankSubscriptionName_Throws(string subscriptionName)
    {
        // Arrange
        var options = new SubscriptionCreationOptions(subscriptionName);

        // Act
        var act = () => ServiceBusOperations.BuildCreateSubscriptionOptions("orders-topic", options);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("Name");
    }

    [Fact]
    public void MapToSubscriptionRuleInfo_WithSqlFilter_MapsExpressionAndAction()
    {
        // Arrange
        var rule = ServiceBusModelFactory.RuleProperties(
            "important",
            new SqlRuleFilter("sys.Label = 'important'"),
            new SqlRuleAction("SET priority = 'high'"));

        // Act
        var info = ServiceBusOperations.MapToSubscriptionRuleInfo(rule);

        // Assert
        info.Name.Should().Be("important");
        info.FilterType.Should().Be(SubscriptionRuleFilterType.Sql);
        info.SqlExpression.Should().Be("sys.Label = 'important'");
        info.DisplayExpression.Should().Be("sys.Label = 'important'");
        info.ActionExpression.Should().Be("SET priority = 'high'");
    }

    [Fact]
    public void MapToSubscriptionRuleInfo_WithCorrelationFilter_MapsProperties()
    {
        // Arrange
        var filter = new CorrelationRuleFilter
        {
            Subject = "important",
            CorrelationId = "corr-1"
        };
        filter.ApplicationProperties["tenant"] = "alpha";
        var rule = ServiceBusModelFactory.RuleProperties("correlated", filter, null);

        // Act
        var info = ServiceBusOperations.MapToSubscriptionRuleInfo(rule);

        // Assert
        info.FilterType.Should().Be(SubscriptionRuleFilterType.Correlation);
        info.DisplayExpression.Should().Contain("Subject = important");
        info.DisplayExpression.Should().Contain("CorrelationId = corr-1");
        info.DisplayExpression.Should().Contain("tenant = alpha");
        info.CorrelationProperties.Should().Contain("Subject", "important");
        info.CorrelationProperties.Should().Contain("CorrelationId", "corr-1");
        info.CorrelationProperties.Should().Contain("tenant", "alpha");
    }

    [Fact]
    public void MapToSubscriptionRuleInfo_WithApplicationPropertyMatchingReservedField_PreservesReservedField()
    {
        // Arrange
        var filter = new CorrelationRuleFilter
        {
            Subject = "reserved"
        };
        filter.ApplicationProperties["Subject"] = "application";
        var rule = ServiceBusModelFactory.RuleProperties("correlated", filter, null);

        // Act
        var info = ServiceBusOperations.MapToSubscriptionRuleInfo(rule);

        // Assert
        info.DisplayExpression.Should().Contain("Subject = reserved");
        info.DisplayExpression.Should().NotContain("Subject = application");
        info.CorrelationProperties.Should().Contain("Subject", "reserved");
    }

    [Fact]
    public void MapToSubscriptionRuleInfo_WithTrueFilter_MapsDisplayExpression()
    {
        // Arrange
        var rule = ServiceBusModelFactory.RuleProperties(RuleProperties.DefaultRuleName, new TrueRuleFilter(), null);

        // Act
        var info = ServiceBusOperations.MapToSubscriptionRuleInfo(rule);

        // Assert
        info.FilterType.Should().Be(SubscriptionRuleFilterType.True);
        info.DisplayExpression.Should().Be("True");
    }

    [Fact]
    public void BuildCreateRuleOptions_WithSqlFilter_MapsFilterAndAction()
    {
        // Arrange
        var options = new SubscriptionRuleCreationOptions(
            "important",
            "sys.Label = 'important'",
            ActionExpression: "SET priority = 'high'");

        // Act
        var sdkOptions = ServiceBusOperations.BuildCreateRuleOptions(options);

        // Assert
        sdkOptions.Name.Should().Be("important");
        sdkOptions.Filter.Should().BeOfType<SqlRuleFilter>()
            .Which.SqlExpression.Should().Be("sys.Label = 'important'");
        sdkOptions.Action.Should().BeOfType<SqlRuleAction>()
            .Which.SqlExpression.Should().Be("SET priority = 'high'");
    }

    [Fact]
    public void BuildCreateRuleOptions_WithCorrelationFilter_MapsProperties()
    {
        // Arrange
        var options = new SubscriptionRuleCreationOptions(
            "correlated",
            FilterType: SubscriptionRuleFilterType.Correlation,
            CorrelationProperties: new Dictionary<string, string>
            {
                ["Subject"] = "important",
                ["CorrelationId"] = "corr-1",
                ["tenant"] = "alpha"
            });

        // Act
        var sdkOptions = ServiceBusOperations.BuildCreateRuleOptions(options);

        // Assert
        var filter = sdkOptions.Filter.Should().BeOfType<CorrelationRuleFilter>().Subject;
        filter.Subject.Should().Be("important");
        filter.CorrelationId.Should().Be("corr-1");
        filter.ApplicationProperties.Should().Contain("tenant", "alpha");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void BuildCreateRuleOptions_WithBlankName_Throws(string ruleName)
    {
        // Arrange
        var options = new SubscriptionRuleCreationOptions(ruleName, "1 = 1");

        // Act
        var act = () => ServiceBusOperations.BuildCreateRuleOptions(options);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("Name");
    }

    [Fact]
    public void BuildCreateRuleOptions_WithMissingSqlExpression_Throws()
    {
        // Arrange
        var options = new SubscriptionRuleCreationOptions("important", "");

        // Act
        var act = () => ServiceBusOperations.BuildCreateRuleOptions(options);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("SqlExpression");
    }

    [Fact]
    public async Task PeekSessionMessagesAsync_WhenDeadLetter_UsesStandardDeadLetterReceiver()
    {
        // Arrange
        var client = new RecordingServiceBusClient();

        // Act
        await ServiceBusOperations.PeekSessionMessagesAsync(
            client,
            "orders",
            null,
            25,
            0,
            deadLetter: true,
            CancellationToken.None);

        // Assert
        client.CreatedQueueName.Should().Be("orders");
        client.CreatedReceiverOptions.Should().NotBeNull();
        client.CreatedReceiverOptions!.SubQueue.Should().Be(SubQueue.DeadLetter);
        client.SessionAcceptWasCalled.Should().BeFalse();
    }

    [Fact]
    public async Task PeekSessionMessagesAsync_WithSessionIdAndDeadLetter_UsesStandardDeadLetterReceiver()
    {
        // Arrange
        var client = new RecordingServiceBusClient(
        [
            ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: "matching", sequenceNumber: 1, sessionId: "session-a"),
            ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: "other", sequenceNumber: 2, sessionId: "session-b")
        ]);

        // Act
        var messages = await ServiceBusOperations.PeekSessionMessagesAsync(
            client,
            "orders",
            null,
            "session-a",
            25,
            0,
            deadLetter: true,
            CancellationToken.None);

        // Assert
        messages.Should().ContainSingle();
        messages[0].MessageId.Should().Be("matching");
        client.CreatedQueueName.Should().Be("orders");
        client.CreatedReceiverOptions.Should().NotBeNull();
        client.CreatedReceiverOptions!.SubQueue.Should().Be(SubQueue.DeadLetter);
        client.SessionAcceptWasCalled.Should().BeFalse();
    }

    [Fact]
    public async Task ResubmitDeadLetterMessagesDetailedAsync_ReceivesFromDlqWithoutDeferredLookup()
    {
        // Arrange
        var receivedMessages = new[]
        {
            ServiceBusModelFactory.ServiceBusReceivedMessage(BinaryData.FromString("other"), messageId: "other", sequenceNumber: 1),
            ServiceBusModelFactory.ServiceBusReceivedMessage(BinaryData.FromString("target"), messageId: "target", sequenceNumber: 2)
        };
        var client = new RecordingServiceBusClient(receivedMessages);
        var selectedMessage = new MessageInfo(
            "target", null, "application/json", "target", DateTimeOffset.UtcNow, null,
            2, 1, null, new Dictionary<string, object>());

        // Act
        var result = await ServiceBusOperations.ResubmitDeadLetterMessagesDetailedAsync(
            client,
            "orders",
            null,
            [selectedMessage],
            ct: CancellationToken.None);

        // Assert
        result.SucceededCount.Should().Be(1);
        client.CreatedReceiverOptions!.SubQueue.Should().Be(SubQueue.DeadLetter);
        client.Receiver.DeferredReceiveWasCalled.Should().BeFalse();
        client.Receiver.CompletedSequenceNumbers.Should().ContainSingle().Which.Should().Be(2);
        client.Receiver.AbandonedSequenceNumbers.Should().ContainSingle().Which.Should().Be(1);
        client.Sender.SentMessages.Should().ContainSingle(message => message.Body.ToString() == "target");
    }

    [Fact]
    public async Task ResubmitDeadLetterMessagesDetailedAsync_WhenDlqCompleteFailsAfterSend_IsNotRetryable()
    {
        // Arrange - the copy reaches the queue, then removing it from the DLQ fails with a transient error
        var deadLetter = ServiceBusModelFactory.ServiceBusReceivedMessage(
            BinaryData.FromString("target"), messageId: "target", sequenceNumber: 7);
        var receiver = new FailingCompleteReceiver([deadLetter]);
        var client = new SingleReceiverClient(receiver);
        var selected = new MessageInfo(
            "target", null, "application/json", "target", DateTimeOffset.UtcNow, null,
            7, 1, null, new Dictionary<string, object>());

        // Act
        var result = await ServiceBusOperations.ResubmitDeadLetterMessagesDetailedAsync(
            client, "orders", null, [selected], ct: CancellationToken.None);

        // Assert - resuming would send a second copy
        client.Sender.SentMessages.Should().ContainSingle();
        result.SucceededCount.Should().Be(0);
        result.CanResume.Should().BeFalse();
        result.Failures.Should().ContainSingle().Which.Kind.Should().Be(BulkOperationFailureKind.NonRetryable);
    }

    [Fact]
    public async Task DeleteMessagesDetailedAsync_WhenSessionRequired_AcceptsSelectedSession()
    {
        // Arrange
        var receivedMessage = ServiceBusModelFactory.ServiceBusReceivedMessage(
            BinaryData.FromString("target"),
            messageId: "target",
            sequenceNumber: 7,
            sessionId: "session-a");
        var client = new RecordingServiceBusClient([receivedMessage], allowSessionReceiver: true);

        // Act
        var result = await ServiceBusOperations.DeleteMessagesDetailedAsync(
            client,
            "orders",
            null,
            [new MessageIdentifier(7, "target", "session-a")],
            deadLetter: false,
            ct: CancellationToken.None,
            requiresSession: true);

        // Assert
        result.SucceededCount.Should().Be(1);
        client.AcceptedSessionId.Should().Be("session-a");
        client.SessionReceiver.CompletedSequenceNumbers.Should().ContainSingle().Which.Should().Be(7);
    }

    [Fact]
    public async Task ResubmitDeadLetterMessagesDetailedAsync_WithSessionMessage_UsesPlainDeadLetterReceiver()
    {
        // Arrange
        var receivedMessage = ServiceBusModelFactory.ServiceBusReceivedMessage(
            BinaryData.FromString("target"),
            messageId: "target",
            sequenceNumber: 7,
            sessionId: "session-a");
        var client = new RecordingServiceBusClient([receivedMessage]);
        var selectedMessage = new MessageInfo(
            "target", null, "application/json", "target", DateTimeOffset.UtcNow, null,
            7, 1, "session-a", new Dictionary<string, object>());

        // Act
        var result = await ServiceBusOperations.ResubmitDeadLetterMessagesDetailedAsync(
            client,
            "orders",
            null,
            [selectedMessage],
            ct: CancellationToken.None);

        // Assert
        result.SucceededCount.Should().Be(1);
        client.SessionAcceptWasCalled.Should().BeFalse();
        client.CreatedReceiverOptions!.SubQueue.Should().Be(SubQueue.DeadLetter);
        client.Receiver.CompletedSequenceNumbers.Should().ContainSingle().Which.Should().Be(7);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DeleteMessagesDetailedAsync_WhenBrokerRefusesSessionReceiver_UsesPlainReceiver(
        bool deadLetter,
        bool requiresSession)
    {
        // Sessions are refused on dead-letter queues and on entities that do not require them,
        // even when the message itself carries a session ID.
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            BinaryData.FromString("target"), messageId: "target", sequenceNumber: 7, sessionId: "session-a");
        var client = new RecordingServiceBusClient([message]);

        var result = await ServiceBusOperations.DeleteMessagesDetailedAsync(
            client, "orders", null, [new MessageIdentifier(7, "target", "session-a")],
            deadLetter, requiresSession: requiresSession);

        result.SucceededCount.Should().Be(1);
        client.SessionAcceptWasCalled.Should().BeFalse();
        client.Receiver.CompletedSequenceNumbers.Should().Equal(7);
    }

    [Fact]
    public async Task DeleteMessagesDetailedAsync_WhenSequenceNumberBelongsToAnotherMessage_LeavesItAlone()
    {
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            BinaryData.FromString("b"), messageId: "from-queue-b", sequenceNumber: 7);
        var client = new RecordingServiceBusClient([message]);

        var result = await ServiceBusOperations.DeleteMessagesDetailedAsync(
            client, "queue-b", null, [new MessageIdentifier(7, "from-queue-a")], deadLetter: false);

        result.SucceededCount.Should().Be(0);
        client.Receiver.CompletedSequenceNumbers.Should().BeEmpty();
    }

    [Fact]
    public async Task ReceiveMessagesAsync_FromDeadLetterOfSessionEntity_UsesPlainReceiverAndCanSettle()
    {
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            BinaryData.FromString("dead"), messageId: "dead", sequenceNumber: 7, sessionId: "session-a");
        var client = new RecordingServiceBusClient([message]);

        var received = await ServiceBusOperations.ReceiveMessagesAsync(
            client, "orders", null, 10, deadLetter: true, requiresSession: true, sessionId: null, CancellationToken.None);
        await ServiceBusOperations.CompleteMessageAsync(client, received.Single(), CancellationToken.None);

        client.SessionAcceptWasCalled.Should().BeFalse();
        client.Receiver.CompletedSequenceNumbers.Should().Equal(7);
    }

    [Fact]
    public async Task ResendMessagesDetailedAsync_WithValueBody_ShowsTextAndKeepsBodyType()
    {
        var amqp = new AmqpAnnotatedMessage(AmqpMessageBody.FromValue("jms text"));
        amqp.Header.DeliveryCount = 1;
        var message = ServiceBusOperations.MapToMessageInfo(
            ServiceBusReceivedMessage.FromAmqpMessage(amqp, BinaryData.FromBytes(Guid.NewGuid().ToByteArray())));
        var client = new RecordingServiceBusClient();

        await ServiceBusOperations.ResendMessagesDetailedAsync(client, "orders", [message]);

        message.Body.Should().Be("jms text");
        client.Sender.SentMessages.Single().GetRawAmqpMessage().Body.TryGetValue(out var value).Should().BeTrue();
        value.Should().Be("jms text");
    }

    [Theory]
    [InlineData(ServiceBusFailureReason.ServiceTimeout, 0, 2)]
    [InlineData(ServiceBusFailureReason.MessageSizeExceeded, 2, 0)]
    public async Task ResendMessagesDetailedAsync_WhenBatchFails_ResendsOnlyIfBrokerRefusedTheBatch(
        ServiceBusFailureReason reason,
        int expectedSingleSends,
        int expectedNonRetryable)
    {
        // After a timeout the broker may already hold the batch; sending again would duplicate it.
        var client = new RecordingServiceBusClient();
        client.Sender.BatchFailure = new ServiceBusException("batch failed", reason);
        var messages = Enumerable.Range(1, 2).Select(i => new MessageInfo(
            $"m{i}", null, null, "body", DateTimeOffset.UtcNow, null, i, 1, null, new Dictionary<string, object>()));

        var result = await ServiceBusOperations.ResendMessagesDetailedAsync(client, "orders", messages);

        client.Sender.SentMessages.Should().HaveCount(expectedSingleSends);
        result.NonRetryableFailureCount.Should().Be(expectedNonRetryable);
        result.CanResume.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteMessagesDetailedAsync_WhenTargetIsBehindAFullBatch_FindsItAndAbandonsOthersOnce()
    {
        // Arrange - target is message 150, behind one full receive batch
        var messages = Enumerable.Range(1, 150)
            .Select(i => ServiceBusModelFactory.ServiceBusReceivedMessage(
                BinaryData.FromString($"m{i}"), messageId: $"m{i}", sequenceNumber: i))
            .ToList();
        var receiver = new BrokerLikeReceiver(messages);
        var client = new SingleReceiverClient(receiver);

        // Act
        var result = await ServiceBusOperations.DeleteMessagesDetailedAsync(
            client,
            "orders",
            null,
            [new MessageIdentifier(150, "m150", null)],
            deadLetter: false,
            ct: CancellationToken.None);

        // Assert
        result.SucceededCount.Should().Be(1);
        receiver.CompletedSequenceNumbers.Should().Equal(150);
        receiver.DeliveryCounts.Where(pair => pair.Key != 150).Should().OnlyContain(pair => pair.Value == 1);
    }

    [Fact]
    public async Task PurgeMessagesDetailedAsync_WithLiveTraffic_StopsAtMessagesSentAfterPurgeStarted()
    {
        // Arrange - 150 old messages, and a new one arrives on every receive
        var messages = Enumerable.Range(1, 150)
            .Select(i => ServiceBusModelFactory.ServiceBusReceivedMessage(
                BinaryData.FromString($"m{i}"), sequenceNumber: i, enqueuedTime: DateTimeOffset.UtcNow.AddHours(-1)))
            .ToList();
        var nextSequence = 1000L;
        var receiver = new BrokerLikeReceiver(messages, onReceive: () => messages.Add(
            ServiceBusModelFactory.ServiceBusReceivedMessage(
                BinaryData.FromString("live"), sequenceNumber: nextSequence++, enqueuedTime: DateTimeOffset.UtcNow.AddSeconds(1))));
        var client = new SingleReceiverClient(receiver);

        // Act
        var result = await ServiceBusOperations.PurgeMessagesDetailedAsync(
            client, "orders", null, deadLetter: false, ct: CancellationToken.None);

        // Assert
        result.SucceededCount.Should().Be(150);
        receiver.CompletedSequenceNumbers.Should().OnlyContain(sequence => sequence <= 150);
        messages.Should().OnlyContain(message => message.SequenceNumber >= 1000);
    }

    [Fact]
    public async Task PurgeMessagesDetailedAsync_OnSessionEntity_DrainsEverySessionAndStopsAtNewMessages()
    {
        // Arrange - session-b also has a message sent after the purge starts
        var old = DateTimeOffset.UtcNow.AddHours(-1);
        var client = new SessionQueueClient(
        [
            ServiceBusModelFactory.ServiceBusReceivedMessage(sequenceNumber: 1, sessionId: "session-a", enqueuedTime: old),
            ServiceBusModelFactory.ServiceBusReceivedMessage(sequenceNumber: 2, sessionId: "session-b", enqueuedTime: old),
            ServiceBusModelFactory.ServiceBusReceivedMessage(sequenceNumber: 3, sessionId: "session-b", enqueuedTime: DateTimeOffset.UtcNow.AddMinutes(5)),
            ServiceBusModelFactory.ServiceBusReceivedMessage(sequenceNumber: 4, sessionId: "session-c", enqueuedTime: old)
        ]);

        // Act
        var result = await ServiceBusOperations.PurgeMessagesDetailedAsync(
            client, "orders", null, deadLetter: false, requiresSession: true);

        // Assert
        result.SucceededCount.Should().Be(3);
        client.Messages.Should().ContainSingle().Which.SequenceNumber.Should().Be(3);
        client.LockedSessions.Should().BeEmpty();
    }

    private static ServiceBusReceivedMessage SessionMessage(long sequenceNumber, string sessionId, bool isNew = false) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            sequenceNumber: sequenceNumber,
            sessionId: sessionId,
            enqueuedTime: isNew ? DateTimeOffset.UtcNow.AddMinutes(5) : DateTimeOffset.UtcNow.AddHours(-1));

    [Fact]
    public async Task PurgeMessagesDetailedAsync_WhenAHeldSessionLockExpires_StillDrainsTheNextSession()
    {
        var client = new SessionQueueClient([SessionMessage(1, "session-a", isNew: true), SessionMessage(2, "session-b")])
        {
            ExpiringSession = "session-a",
            Expirations = 1
        };

        var result = await ServiceBusOperations.PurgeMessagesDetailedAsync(
            client, "orders", null, deadLetter: false, requiresSession: true);

        result.SucceededCount.Should().Be(1);
        result.Status.Should().Be(BulkOperationCompletionStatus.Succeeded);
        client.Messages.Should().ContainSingle().Which.SequenceNumber.Should().Be(1);
        client.LockedSessions.Should().BeEmpty();
    }

    [Fact]
    public async Task PurgeMessagesDetailedAsync_WhenASessionIsInUseElsewhere_ReportsPartialResult()
    {
        var client = new SessionQueueClient([SessionMessage(1, "session-a"), SessionMessage(2, "session-b")]);
        client.LockedSessions["session-b"] = new object();

        var result = await ServiceBusOperations.PurgeMessagesDetailedAsync(
            client, "orders", null, deadLetter: false, requiresSession: true);

        result.SucceededCount.Should().Be(1);
        result.Status.Should().Be(BulkOperationCompletionStatus.PartialFailure);
        result.FinalSummary.Should().Contain("sessions");
    }

    [Fact]
    public async Task PurgeMessagesDetailedAsync_WhenAHeldSessionKeepsComingBack_StopsAndReportsPartialResult()
    {
        var client = new SessionQueueClient([SessionMessage(1, "session-a", isNew: true), SessionMessage(2, "session-b")])
        {
            ExpiringSession = "session-a",
            Expirations = int.MaxValue
        };

        var result = await ServiceBusOperations.PurgeMessagesDetailedAsync(
            client, "orders", null, deadLetter: false, requiresSession: true);

        result.SucceededCount.Should().Be(0);
        result.Status.Should().Be(BulkOperationCompletionStatus.PartialFailure);
        client.LockedSessions.Should().BeEmpty();
    }

    [Fact]
    public async Task PurgeMessagesDetailedAsync_WhenTheFinalCheckFails_DoesNotReportSuccess()
    {
        var client = new SessionQueueClient([SessionMessage(1, "session-a")])
        {
            PeekFailure = new ServiceBusException("peek failed", ServiceBusFailureReason.ServiceTimeout)
        };

        var result = await ServiceBusOperations.PurgeMessagesDetailedAsync(
            client, "orders", null, deadLetter: false, requiresSession: true);

        result.SucceededCount.Should().Be(1);
        result.Status.Should().Be(BulkOperationCompletionStatus.PartialFailure);
        result.FinalSummary.Should().Contain("Could not check");
    }

    [Fact]
    public async Task PurgeMessagesDetailedAsync_WhenADeleteFails_ReportsTheMessagesAlreadyDeleted()
    {
        var client = new SessionQueueClient([SessionMessage(1, "session-a"), SessionMessage(2, "session-a"), SessionMessage(3, "session-b")])
        {
            FailCompleteOf = 2
        };

        var result = await ServiceBusOperations.PurgeMessagesDetailedAsync(
            client, "orders", null, deadLetter: false, requiresSession: true);

        result.SucceededCount.Should().Be(1);
        result.Status.Should().Be(BulkOperationCompletionStatus.PartialFailure);
        result.FinalSummary.Should().Contain("Lock lost");
        client.LockedSessions.Should().BeEmpty();
    }

    [Fact]
    public async Task ReceiveMessagesAsync_FromDeadLetterWithSession_FindsMessagesBehindOtherSessions()
    {
        var messages = Enumerable.Range(1, 150).Select(i => SessionMessage(i, i == 150 ? "session-b" : "session-a")).ToList();
        var receiver = new BrokerLikeReceiver(messages);

        var received = await ServiceBusOperations.ReceiveMessagesAsync(
            new SingleReceiverClient(receiver), "orders", null, 10, deadLetter: true, requiresSession: true,
            sessionId: "session-b", CancellationToken.None);

        received.Should().ContainSingle().Which.Message.SequenceNumber.Should().Be(150);
        receiver.DeliveryCounts.Values.Should().OnlyContain(count => count == 1);
        receiver.LockedSequenceNumbers.Should().Equal(150);
    }

    [Theory]
    [InlineData(ServiceBusFailureReason.ServiceTimeout, false)]
    [InlineData(ServiceBusFailureReason.ServiceBusy, true)]
    public async Task ResubmitDeadLetterMessagesDetailedAsync_WhenSendFails_IsRetryableOnlyIfNothingWasSent(
        ServiceBusFailureReason reason,
        bool expectedCanResume)
    {
        var client = new RecordingServiceBusClient(
            [ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: "m1", sequenceNumber: 1)]);
        client.Sender.SendFailure = new ServiceBusException("send failed", reason);

        var result = await ServiceBusOperations.ResubmitDeadLetterMessagesDetailedAsync(
            client, "orders", null,
            [new MessageInfo("m1", null, null, "", DateTimeOffset.UtcNow, null, 1, 1, null, new Dictionary<string, object>())]);

        result.SucceededCount.Should().Be(0);
        result.CanResume.Should().Be(expectedCanResume);
    }

    [Fact(Skip = "Integration test - requires Service Bus client setup. Functionality verified through manual testing.")]
    public async Task PeekMessagesAsync_WithSequenceNumber_ShouldCallPeekWithSequenceNumber()
    {
        // Arrange
        var receiver = Substitute.For<ServiceBusReceiver>();
        receiver.PeekMessagesAsync(50, 12345, Arg.Any<CancellationToken>())
                .Returns(new List<ServiceBusReceivedMessage>().AsReadOnly());
        
        var sut = CreateOperations(receiver);
        
        // Act
        await sut.PeekMessagesAsync("queue", null, 50, 12345, false, false);
        
        // Assert
        await receiver.Received(1).PeekMessagesAsync(50, 12345, Arg.Any<CancellationToken>());
    }
    
    [Fact]
    public async Task ResendMessagesAsync_WithBinaryBody_SendsOriginalBytes()
    {
        byte[] bytes = [0xFF, 0x00, 0xC3, 0x28];
        var message = ServiceBusOperations.MapToMessageInfo(
            ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(bytes), messageId: "bin", sequenceNumber: 1));
        var client = new RecordingServiceBusClient();

        await ServiceBusOperations.ResendMessagesDetailedAsync(client, "orders", [message]);

        client.Sender.SentMessages.Should().ContainSingle()
            .Which.Body.ToArray().Should().Equal(bytes);
    }

    private IServiceBusOperations CreateOperations(ServiceBusReceiver receiver)
    {
        // This is a placeholder - the real implementation would require complex mocking
        throw new NotImplementedException("This test requires Service Bus client infrastructure setup");
    }

    private sealed class RecordingServiceBusClient(
        IReadOnlyList<ServiceBusReceivedMessage>? messages = null,
        bool allowSessionReceiver = false) : ServiceBusClient
    {
        private readonly IReadOnlyList<ServiceBusReceivedMessage> _messages = messages ?? [];

        public string? CreatedQueueName { get; private set; }
        public ServiceBusReceiverOptions? CreatedReceiverOptions { get; private set; }
        public bool SessionAcceptWasCalled { get; private set; }
        public string? AcceptedSessionId { get; private set; }
        public FakeReceiver Receiver { get; } = new(messages ?? []);
        public FakeSessionReceiver SessionReceiver { get; } = new(messages ?? []);
        public FakeSender Sender { get; } = new();

        public override ServiceBusReceiver CreateReceiver(string queueName, ServiceBusReceiverOptions options)
        {
            CreatedQueueName = queueName;
            CreatedReceiverOptions = options;
            return Receiver;
        }

        public override ServiceBusSender CreateSender(string queueOrTopicName) => Sender;

        public override Task<ServiceBusSessionReceiver> AcceptNextSessionAsync(
            string queueName,
            ServiceBusSessionReceiverOptions options,
            CancellationToken cancellationToken = default)
        {
            SessionAcceptWasCalled = true;
            throw new InvalidOperationException("Session receiver should not be used for dead-letter subqueues.");
        }

        public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(
            string queueName,
            string sessionId,
            ServiceBusSessionReceiverOptions options,
            CancellationToken cancellationToken = default)
        {
            SessionAcceptWasCalled = true;
            AcceptedSessionId = sessionId;
            if (allowSessionReceiver)
            {
                return Task.FromResult<ServiceBusSessionReceiver>(SessionReceiver);
            }

            throw new InvalidOperationException("Session receiver should not be used for dead-letter subqueues.");
        }
    }

    /// <summary>Offers the first unlocked session with messages, and times out when there is none.</summary>
    private sealed class SessionQueueClient(List<ServiceBusReceivedMessage> messages) : ServiceBusClient
    {
        public List<ServiceBusReceivedMessage> Messages => messages;
        public Dictionary<string, object> LockedSessions { get; } = [];
        public string? ExpiringSession { get; init; }
        public int Expirations { get; set; }
        public ServiceBusException? PeekFailure { get; init; }
        public long? FailCompleteOf { get; init; }

        public override ServiceBusReceiver CreateReceiver(string queueName, ServiceBusReceiverOptions options) =>
            new FakeReceiver(messages) { PeekFailure = PeekFailure };

        public override Task<ServiceBusSessionReceiver> AcceptNextSessionAsync(
            string queueName,
            ServiceBusSessionReceiverOptions options,
            CancellationToken cancellationToken = default)
        {
            if (Expirations > 0 && ExpiringSession != null && LockedSessions.Remove(ExpiringSession))
            {
                Expirations--;
            }

            var sessionId = messages.Select(message => message.SessionId).FirstOrDefault(id => !LockedSessions.ContainsKey(id));
            if (sessionId == null)
            {
                throw new ServiceBusException("No session", ServiceBusFailureReason.ServiceTimeout);
            }

            var receiver = new Receiver(this, sessionId);
            LockedSessions[sessionId] = receiver;
            return Task.FromResult<ServiceBusSessionReceiver>(receiver);
        }

        private sealed class Receiver(SessionQueueClient client, string sessionId) : ServiceBusSessionReceiver
        {
            public override string SessionId => sessionId;

            public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
                int maxMessages,
                TimeSpan? maxWaitTime = null,
                CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(
                    client.Messages.Where(message => message.SessionId == sessionId).Take(maxMessages).ToList());

            public override Task CompleteMessageAsync(
                ServiceBusReceivedMessage message,
                CancellationToken cancellationToken = default)
            {
                if (message.SequenceNumber == client.FailCompleteOf)
                {
                    return Task.FromException(new ServiceBusException("Lock lost", ServiceBusFailureReason.SessionLockLost));
                }

                client.Messages.Remove(message);
                return Task.CompletedTask;
            }

            public override Task AbandonMessageAsync(
                ServiceBusReceivedMessage message,
                IDictionary<string, object>? propertiesToModify = null,
                CancellationToken cancellationToken = default) => Task.CompletedTask;

            public override ValueTask DisposeAsync()
            {
                if (client.LockedSessions.GetValueOrDefault(sessionId) == this)
                {
                    client.LockedSessions.Remove(sessionId);
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class SingleReceiverClient(ServiceBusReceiver receiver) : ServiceBusClient
    {
        public FakeSender Sender { get; } = new();

        public override ServiceBusSender CreateSender(string queueOrTopicName) => Sender;

        public override ServiceBusReceiver CreateReceiver(string queueName, ServiceBusReceiverOptions options) => receiver;

        public override ServiceBusReceiver CreateReceiver(
            string topicName,
            string subscriptionName,
            ServiceBusReceiverOptions options) => receiver;
    }

    /// <summary>Hands out the oldest unlocked messages first, like the broker; abandon unlocks.</summary>
    private sealed class BrokerLikeReceiver(
        List<ServiceBusReceivedMessage> messages,
        Action? onReceive = null) : ServiceBusReceiver
    {
        private readonly HashSet<long> _locked = [];

        public List<long> CompletedSequenceNumbers { get; } = [];
        public Dictionary<long, int> DeliveryCounts { get; } = [];
        public IReadOnlyCollection<long> LockedSequenceNumbers => _locked;

        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
            int maxMessages,
            TimeSpan? maxWaitTime = null,
            CancellationToken cancellationToken = default)
        {
            onReceive?.Invoke();
            var batch = messages.Where(message => !_locked.Contains(message.SequenceNumber)).Take(maxMessages).ToList();
            foreach (var message in batch)
            {
                _locked.Add(message.SequenceNumber);
                DeliveryCounts[message.SequenceNumber] = DeliveryCounts.GetValueOrDefault(message.SequenceNumber) + 1;
            }

            return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(batch);
        }

        public override Task CompleteMessageAsync(
            ServiceBusReceivedMessage message,
            CancellationToken cancellationToken = default)
        {
            CompletedSequenceNumbers.Add(message.SequenceNumber);
            messages.Remove(message);
            return Task.CompletedTask;
        }

        public override Task AbandonMessageAsync(
            ServiceBusReceivedMessage message,
            IDictionary<string, object>? propertiesToModify = null,
            CancellationToken cancellationToken = default)
        {
            _locked.Remove(message.SequenceNumber);
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailingCompleteReceiver(IReadOnlyList<ServiceBusReceivedMessage> messages) : ServiceBusReceiver
    {
        private bool _received;

        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
            int maxMessages,
            TimeSpan? maxWaitTime = null,
            CancellationToken cancellationToken = default)
        {
            var batch = _received ? [] : messages;
            _received = true;
            return Task.FromResult(batch);
        }

        public override Task CompleteMessageAsync(
            ServiceBusReceivedMessage message,
            CancellationToken cancellationToken = default) =>
            throw new ServiceBusException("Lock lost", ServiceBusFailureReason.ServiceTimeout);

        public override Task AbandonMessageAsync(
            ServiceBusReceivedMessage message,
            IDictionary<string, object>? propertiesToModify = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeReceiver(IReadOnlyList<ServiceBusReceivedMessage> messages) : ServiceBusReceiver
    {
        private bool _received;

        public bool DeferredReceiveWasCalled { get; private set; }
        public ServiceBusException? PeekFailure { get; init; }
        public List<long> CompletedSequenceNumbers { get; } = [];
        public List<long> AbandonedSequenceNumbers { get; } = [];

        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekMessagesAsync(
            int maxMessages,
            long? fromSequenceNumber,
            CancellationToken cancellationToken = default)
        {
            if (PeekFailure != null)
            {
                return Task.FromException<IReadOnlyList<ServiceBusReceivedMessage>>(PeekFailure);
            }

            var filteredMessages = fromSequenceNumber.HasValue
                ? messages.Where(message => message.SequenceNumber >= fromSequenceNumber.Value)
                : messages;

            return Task.FromResult(filteredMessages.Take(maxMessages).ToList().AsReadOnly() as IReadOnlyList<ServiceBusReceivedMessage>);
        }

        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
            int maxMessages,
            TimeSpan? maxWaitTime = null,
            CancellationToken cancellationToken = default)
        {
            if (_received)
            {
                return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>([]);
            }

            _received = true;
            return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(messages.Take(maxMessages).ToList());
        }

        public override Task<ServiceBusReceivedMessage> ReceiveDeferredMessageAsync(
            long sequenceNumber,
            CancellationToken cancellationToken = default)
        {
            DeferredReceiveWasCalled = true;
            throw new InvalidOperationException("Deferred receive must not be used for ordinary DLQ messages.");
        }

        public override Task CompleteMessageAsync(
            ServiceBusReceivedMessage message,
            CancellationToken cancellationToken = default)
        {
            CompletedSequenceNumbers.Add(message.SequenceNumber);
            return Task.CompletedTask;
        }

        public override Task AbandonMessageAsync(
            ServiceBusReceivedMessage message,
            IDictionary<string, object>? propertiesToModify = null,
            CancellationToken cancellationToken = default)
        {
            AbandonedSequenceNumbers.Add(message.SequenceNumber);
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSessionReceiver(IReadOnlyList<ServiceBusReceivedMessage> messages) : ServiceBusSessionReceiver
    {
        private bool _received;

        public List<long> CompletedSequenceNumbers { get; } = [];

        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
            int maxMessages,
            TimeSpan? maxWaitTime = null,
            CancellationToken cancellationToken = default)
        {
            if (_received)
            {
                return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>([]);
            }

            _received = true;
            return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(messages.Take(maxMessages).ToList());
        }

        public override Task CompleteMessageAsync(
            ServiceBusReceivedMessage message,
            CancellationToken cancellationToken = default)
        {
            CompletedSequenceNumbers.Add(message.SequenceNumber);
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSender : ServiceBusSender
    {
        public List<ServiceBusMessage> SentMessages { get; } = [];
        public ServiceBusException? BatchFailure { get; set; }
        public ServiceBusException? SendFailure { get; set; }

        public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            if (SendFailure != null)
            {
                return Task.FromException(SendFailure);
            }

            SentMessages.Add(message);
            return Task.CompletedTask;
        }

        public override Task SendMessagesAsync(IEnumerable<ServiceBusMessage> messages, CancellationToken cancellationToken = default)
        {
            if (BatchFailure != null)
            {
                return Task.FromException(BatchFailure);
            }

            SentMessages.AddRange(messages);
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
