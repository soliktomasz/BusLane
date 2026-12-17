namespace BusLane.Tests.Services.ServiceBus;

using Azure.Messaging.ServiceBus;
using BusLane.Models;
using BusLane.Services.ServiceBus;
using FluentAssertions;

public class SessionInspectorSupportTests
{
    [Fact]
    public void BuildSessionInspectorItem_MergesActiveAndDeadLetterSnapshots()
    {
        // Arrange
        var active = new ServiceBusOperations.SessionMessageSnapshot(
            "session-a",
            MessageCount: 4,
            LastActivityAt: DateTimeOffset.Parse("2026-03-07T10:15:00Z"),
            LockedUntil: DateTimeOffset.Parse("2026-03-07T10:20:00Z"),
            State: "active-state");
        var deadLetter = new ServiceBusOperations.SessionMessageSnapshot(
            "session-a",
            MessageCount: 2,
            LastActivityAt: DateTimeOffset.Parse("2026-03-07T10:25:00Z"),
            LockedUntil: null,
            State: null);

        // Act
        SessionInspectorItem item = ServiceBusOperations.BuildSessionInspectorItem(active, deadLetter);

        // Assert
        item.SessionId.Should().Be("session-a");
        item.ActiveMessageCount.Should().Be(4);
        item.DeadLetterMessageCount.Should().Be(2);
        item.TotalMessageCount.Should().Be(6);
        item.HasDeadLetter.Should().BeTrue();
        item.LastActivityAt.Should().Be(DateTimeOffset.Parse("2026-03-07T10:25:00Z"));
        item.LockedUntil.Should().Be(DateTimeOffset.Parse("2026-03-07T10:20:00Z"));
        item.State.Should().Be("active-state");
    }

    [Fact]
    public async Task GetSessionInspectorItemsAsync_WhenDiscoveredSessionIsDrained_SkipsSession()
    {
        // Arrange
        var client = new DrainedSessionServiceBusClient();

        // Act
        var items = await ServiceBusOperations.GetSessionInspectorItemsAsync(client, "orders", null, CancellationToken.None);

        // Assert
        items.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSessionInspectorItemsAsync_CountsDeadLettersPerSessionWithoutSessionReceiver()
    {
        var client = new DrainedSessionServiceBusClient(
        [
            ServiceBusModelFactory.ServiceBusReceivedMessage(sequenceNumber: 1, sessionId: "session-b"),
            ServiceBusModelFactory.ServiceBusReceivedMessage(sequenceNumber: 2, sessionId: "session-b"),
            ServiceBusModelFactory.ServiceBusReceivedMessage(sequenceNumber: 3, sessionId: "session-c")
        ]);

        var items = await ServiceBusOperations.GetSessionInspectorItemsAsync(client, "orders", null, CancellationToken.None);

        items.Should().HaveCount(2);
        items.Single(item => item.SessionId == "session-b").DeadLetterMessageCount.Should().Be(2);
    }

    private sealed class DrainedSessionServiceBusClient(
        IReadOnlyList<ServiceBusReceivedMessage>? deadLetters = null) : ServiceBusClient
    {
        public override ServiceBusReceiver CreateReceiver(string queueName, ServiceBusReceiverOptions options)
        {
            options.SubQueue.Should().Be(SubQueue.DeadLetter);
            return new FakeDeadLetterReceiver(deadLetters ?? []);
        }

        public override Task<ServiceBusSessionReceiver> AcceptNextSessionAsync(
            string queueName,
            ServiceBusSessionReceiverOptions options,
            CancellationToken cancellationToken = default)
        {
            queueName.Should().NotEndWith("/$DeadLetterQueue");
            return Task.FromResult<ServiceBusSessionReceiver>(new FakeSessionReceiver("session-a"));
        }

        public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(
            string queueName,
            string sessionId,
            ServiceBusSessionReceiverOptions options,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<ServiceBusSessionReceiver>(new OperationCanceledException());
        }
    }

    private sealed class FakeDeadLetterReceiver(IReadOnlyList<ServiceBusReceivedMessage> messages) : ServiceBusReceiver
    {
        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekMessagesAsync(
            int maxMessages,
            long? fromSequenceNumber = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(
                messages.Where(m => m.SequenceNumber >= (fromSequenceNumber ?? 0)).Take(maxMessages).ToList());

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSessionReceiver(string sessionId) : ServiceBusSessionReceiver
    {
        public override string SessionId => sessionId;

        public override ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
