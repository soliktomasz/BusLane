namespace BusLane.Tests.ViewModels.Core;

using Azure.Messaging.ServiceBus;
using BusLane.Models;
using BusLane.Models.Logging;
using BusLane.Services.Abstractions;
using BusLane.Services.ServiceBus;
using BusLane.ViewModels.Core;
using FluentAssertions;
using NSubstitute;

public class MessageOperationsViewModelTests
{
    [Fact]
    public void SetSortOrder_AppliesRequestedOrderAndIgnoresRepeats()
    {
        // Arrange
        var sut = CreateSut(Substitute.For<IServiceBusOperations>(), () => "orders", () => null, () => false, () => false);
        var now = DateTimeOffset.UtcNow;
        foreach (var message in new[]
                 {
                     CreateMessage("middle", now.AddMinutes(-1), 2),
                     CreateMessage("newest", now, 3),
                     CreateMessage("oldest", now.AddMinutes(-2), 1)
                 })
        {
            sut.Messages.Add(message);
        }

        // Act / Assert - oldest first
        sut.SetSortOrder(descending: false);
        sut.SortDescending.Should().BeFalse();
        sut.FilteredMessages.Select(m => m.MessageId).Should().Equal("oldest", "middle", "newest");

        // Act / Assert - choosing the current order keeps it
        sut.SetSortOrder(descending: false);
        sut.FilteredMessages.Select(m => m.MessageId).Should().Equal("oldest", "middle", "newest");

        // Act / Assert - newest first
        sut.SetSortOrder(descending: true);
        sut.SortDescending.Should().BeTrue();
        sut.FilteredMessages.Select(m => m.MessageId).Should().Equal("newest", "middle", "oldest");
    }

    [Fact]
    public void ExpandMessageDetails_WithoutSelection_CannotExecute()
    {
        // Arrange
        var sut = CreateSut(Substitute.For<IServiceBusOperations>(), () => "orders", () => null, () => false, () => false);

        // Assert
        sut.ExpandMessageDetailsCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void ExpandMessageDetails_WithSelection_KeepsMessageSelected()
    {
        // Arrange
        var sut = CreateSut(Substitute.For<IServiceBusOperations>(), () => "orders", () => null, () => false, () => false);
        var message = CreateMessage("first", DateTimeOffset.UtcNow, 1);
        sut.SelectMessage(message);

        // Act
        sut.ExpandMessageDetailsCommand.Execute(null);

        // Assert
        sut.IsMessageDetailExpanded.Should().BeTrue();
        sut.SelectedMessage.Should().BeSameAs(message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExpandMessageDetails_WithRowMessage_InspectsThatMessage(bool hasPreviousSelection)
    {
        // Arrange
        var sut = CreateSut(Substitute.For<IServiceBusOperations>(), () => "orders", () => null, () => false, () => false);
        if (hasPreviousSelection)
            sut.SelectMessage(CreateMessage("first", DateTimeOffset.UtcNow, 1));
        var message = CreateMessage("second", DateTimeOffset.UtcNow, 2);

        // Act
        var canInspect = sut.ExpandMessageDetailsCommand.CanExecute(message);
        sut.ExpandMessageDetailsCommand.Execute(message);

        // Assert
        canInspect.Should().BeTrue();
        sut.SelectedMessage.Should().BeSameAs(message);
        sut.IsMessageDetailExpanded.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SelectMessage_AfterExpandedInspection_ReturnsToInlineInspector(bool clearSelection)
    {
        // Arrange
        var sut = CreateSut(Substitute.For<IServiceBusOperations>(), () => "orders", () => null, () => false, () => false);
        sut.SelectMessage(CreateMessage("first", DateTimeOffset.UtcNow, 1));
        sut.ExpandMessageDetailsCommand.Execute(null);

        // Act
        if (clearSelection)
            sut.ClearSelectedMessage();
        else
            sut.SelectMessage(CreateMessage("second", DateTimeOffset.UtcNow, 2));

        // Assert
        sut.IsMessageDetailExpanded.Should().BeFalse();
        sut.ExpandMessageDetailsCommand.CanExecute(null).Should().Be(!clearSelection);
    }

    [Fact]
    public async Task LoadMessagesAsync_AfterDisplayingPage_AddsLoadedMessagesToCorrelationCatalog()
    {
        // Arrange
        var message = CreateMessage("message-1", DateTimeOffset.UtcNow, 1) with
        {
            CorrelationId = "corr-1"
        };
        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync(
                "orders",
                null,
                Arg.Any<int>(),
                null,
                false,
                false,
                null,
                Arg.Any<CancellationToken>())
            .Returns([message]);
        var catalog = Substitute.For<ICorrelationMessageCatalog>();
        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(25);
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            Substitute.For<ILogSink>(),
            () => "orders",
            () => null,
            () => false,
            () => false,
            () => 1,
            _ => { },
            catalog,
            () => new CorrelationSourceContext(
                "demo.servicebus.windows.net",
                ConnectionEnvironment.Development,
                "orders",
                "Queue",
                null,
                null));

        // Act
        await sut.LoadMessagesAsync();

        // Assert
        catalog.Received(1).AddRange(Arg.Is<IEnumerable<CorrelationMessage>>(items =>
            items != null &&
            items.Single().MessageId == "message-1" &&
            items.Single().Source == CorrelationMessageSource.Loaded));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public async Task LoadMessagesAsync_SessionEntityWithoutScope_DoesNotOfferNextPage(long knownMessageCount)
    {
        // Arrange - a cursor from page 1 would skip lower sequence numbers in other sessions
        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync("orders", null, Arg.Any<int>(), null, false, true, null, Arg.Any<CancellationToken>())
            .Returns([
                CreateMessage("a-1", DateTimeOffset.UtcNow, 1),
                CreateMessage("a-3", DateTimeOffset.UtcNow, 3)
            ]);
        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(2);
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            Substitute.For<ILogSink>(),
            () => "orders",
            () => null,
            () => true,
            () => false,
            () => knownMessageCount,
            _ => { });

        // Act
        await sut.LoadMessagesAsync();

        // Assert
        sut.Messages.Should().HaveCount(2);
        sut.CanLoadNextPage.Should().BeFalse();
    }

    [Fact]
    public void MessageSearchText_AfterClearing_DoesNotThrow()
    {
        // Arrange
        var sut = CreateSut(
            Substitute.For<IServiceBusOperations>(),
            () => "orders",
            () => null,
            () => false,
            () => false);

        // Act
        var act = () =>
        {
            sut.MessageSearchText = "first";
            sut.MessageSearchText = string.Empty;
            sut.MessageSearchText = "second";
        };

        // Assert
        act.Should().NotThrow<ObjectDisposedException>();
    }

    [Fact]
    public void CompareMessageOrder_WhenEnqueuedTimeMatches_UsesSequenceNumberTiebreaker()
    {
        // Arrange
        var enqueuedAt = DateTimeOffset.UtcNow;
        var lowSequence = CreateMessage("low", enqueuedAt, 10);
        var highSequence = CreateMessage("high", enqueuedAt, 20);

        // Act
        var descending = MessageOperationsViewModel.CompareMessageOrder(lowSequence, highSequence, sortDescending: true);
        var ascending = MessageOperationsViewModel.CompareMessageOrder(lowSequence, highSequence, sortDescending: false);

        // Assert
        descending.Should().BePositive();
        ascending.Should().BeNegative();
    }

    [Fact]
    public void ResolveCopyMessageBody_WithMessageHavingNullBody_ReturnsNull()
    {
        // Arrange
        var message = new MessageInfo(
            "msg-1",
            null,
            null,
            null!,
            DateTimeOffset.UtcNow,
            null,
            1,
            0,
            null,
            new Dictionary<string, object>());

        // Act
        var text = MessageOperationsViewModel.ResolveCopyMessageBody(message, "selected-body");

        // Assert
        text.Should().BeNull();
    }

    private static MessageInfo CreateMessage(string id, DateTimeOffset enqueuedAt, long sequenceNumber)
    {
        return new MessageInfo(
            id,
            null,
            null,
            "body",
            enqueuedAt,
            null,
            sequenceNumber,
            0,
            null,
            new Dictionary<string, object>());
    }

    private static ReceivedMessageInfo CreateReceivedMessage(string id, long sequenceNumber)
    {
        var sdkMessage = Azure.Messaging.ServiceBus.ServiceBusModelFactory.ServiceBusReceivedMessage(
            messageId: id,
            sequenceNumber: sequenceNumber,
            body: BinaryData.FromString("body"),
            lockedUntil: DateTimeOffset.UtcNow.AddMinutes(1));
        var message = new MessageInfo(
            id,
            null,
            null,
            "body",
            DateTimeOffset.UtcNow,
            null,
            sequenceNumber,
            0,
            null,
            new Dictionary<string, object>(),
            LockedUntil: sdkMessage.LockedUntil);
        return new ReceivedMessageInfo(message, sdkMessage, "orders", null, false, false, null);
    }

    private static MessageOperationsViewModel CreateSut(
        IServiceBusOperations operations,
        Func<string?> getEntityName,
        Func<string?> getSubscriptionName,
        Func<bool> getRequiresSession,
        Func<bool> getShowDeadLetter)
    {
        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(25);
        return new MessageOperationsViewModel(
            () => operations,
            preferences,
            Substitute.For<ILogSink>(),
            getEntityName,
            getSubscriptionName,
            getRequiresSession,
            getShowDeadLetter,
            () => 0,
            _ => { });
    }

    [Fact]
    public void ResolveCopyMessageBody_WithoutMessage_ReturnsFormattedMessageBody()
    {
        // Act
        var text = MessageOperationsViewModel.ResolveCopyMessageBody(null, "selected-body");

        // Assert
        text.Should().Be("selected-body");
    }

    [Fact]
    public async Task LoadMessagesAsync_WhenSessionScopeIsActive_PassesSessionIdToOperations()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync(
                "orders",
                null,
                Arg.Any<int>(),
                null,
                false,
                true,
                "session-a",
                Arg.Any<CancellationToken>())
            .Returns(Array.Empty<MessageInfo>());

        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(25);

        var logSink = Substitute.For<ILogSink>();
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            logSink,
            () => "orders",
            () => null,
            () => true,
            () => false,
            () => 4,
            _ => { });

        sut.OpenSessionScope("session-a", knownTotalCount: 4);

        // Act
        await sut.LoadMessagesAsync();

        // Assert
        await operations.Received(1).PeekMessagesAsync(
            "orders",
            null,
            25,
            null,
            false,
            true,
            "session-a",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReceiveLockedMessagesCommand_LoadsReceivedMessagesIntoLockedCollection()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        var received = CreateReceivedMessage("msg-1", 10);
        operations.ReceiveMessagesAsync("orders", null, 25, false, false, null, Arg.Any<CancellationToken>())
            .Returns([received]);
        var sut = CreateSut(operations, () => "orders", () => null, () => false, () => false);

        // Act
        await sut.ReceiveLockedMessagesCommand.ExecuteAsync(null);

        // Assert
        sut.LockedMessages.Should().ContainSingle().Which.Message.MessageId.Should().Be("msg-1");
        sut.SelectedLockedMessage.Should().Be(received);
    }

    [Fact]
    public async Task CompleteLockedMessageCommand_RemovesSettledMessage()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        var received = CreateReceivedMessage("msg-1", 10);
        operations.ReceiveMessagesAsync("orders", null, 25, false, false, null, Arg.Any<CancellationToken>())
            .Returns([received]);
        var sut = CreateSut(operations, () => "orders", () => null, () => false, () => false);
        await sut.ReceiveLockedMessagesCommand.ExecuteAsync(null);

        // Act
        await sut.CompleteLockedMessageCommand.ExecuteAsync(received);

        // Assert
        await operations.Received(1).CompleteMessageAsync(received, Arg.Any<CancellationToken>());
        sut.LockedMessages.Should().BeEmpty();
        sut.SelectedLockedMessage.Should().BeNull();
    }

    [Fact]
    public async Task ReceiveDeferredMessagesCommand_WithSequenceText_ParsesNumbersAndLoadsMessages()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        var received = CreateReceivedMessage("msg-42", 42);
        operations.ReceiveDeferredMessagesAsync(
                "orders",
                null,
                Arg.Is<IEnumerable<long>>(s => s.SequenceEqual(new[] { 40L, 42L })),
                false,
                null,
                Arg.Any<CancellationToken>())
            .Returns([received]);
        var sut = CreateSut(operations, () => "orders", () => null, () => false, () => false);
        sut.DeferredSequenceNumbersText = "40, 42";

        // Act
        await sut.ReceiveDeferredMessagesCommand.ExecuteAsync(null);

        // Assert
        sut.LockedMessages.Should().ContainSingle().Which.Message.SequenceNumber.Should().Be(42);
    }

    [Fact]
    public async Task ReceiveDeferredMessagesAsync_WhenAlreadyLoading_DoesNotStartSecondReceive()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        var receiveCompletion = new TaskCompletionSource<IReadOnlyList<ReceivedMessageInfo>>();
        operations.ReceiveDeferredMessagesAsync(
                "orders",
                null,
                Arg.Any<IEnumerable<long>>(),
                false,
                null,
                Arg.Any<CancellationToken>())
            .Returns(_ => receiveCompletion.Task);
        var sut = CreateSut(operations, () => "orders", () => null, () => false, () => false);
        sut.DeferredSequenceNumbersText = "42";

        // Act
        var firstReceive = sut.ReceiveDeferredMessagesAsync();
        await Task.Yield();
        await sut.ReceiveDeferredMessagesAsync();
        receiveCompletion.SetResult([]);
        await firstReceive;

        // Assert
        await operations.Received(1).ReceiveDeferredMessagesAsync(
            "orders",
            null,
            Arg.Any<IEnumerable<long>>(),
            false,
            null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompleteLockedMessageCommand_WhenOperationFails_KeepsMessageAndSetsStatus()
    {
        // Arrange
        var status = string.Empty;
        var operations = Substitute.For<IServiceBusOperations>();
        var received = CreateReceivedMessage("msg-1", 10);
        operations.ReceiveMessagesAsync("orders", null, 25, false, false, null, Arg.Any<CancellationToken>())
            .Returns([received]);
        operations.CompleteMessageAsync(received, Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("settlement failed"));
        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(25);
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            Substitute.For<ILogSink>(),
            () => "orders",
            () => null,
            () => false,
            () => false,
            () => 0,
            message => status = message);
        await sut.ReceiveLockedMessagesCommand.ExecuteAsync(null);

        // Act
        await sut.CompleteLockedMessageCommand.ExecuteAsync(received);

        // Assert
        sut.LockedMessages.Should().Contain(received);
        status.Should().Be("Unable to complete message: settlement failed");
    }

    [Fact]
    public async Task RenewLockedMessageCommand_WhenSuccessful_RefreshesLockedUntil()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        var received = CreateReceivedMessage("msg-1", 10);
        var renewedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
        operations.ReceiveMessagesAsync("orders", null, 25, false, false, null, Arg.Any<CancellationToken>())
            .Returns([received]);
        operations.RenewMessageLockAsync(received, Arg.Any<CancellationToken>())
            .Returns(renewedUntil);
        var sut = CreateSut(operations, () => "orders", () => null, () => false, () => false);
        await sut.ReceiveLockedMessagesCommand.ExecuteAsync(null);

        // Act
        await sut.RenewLockedMessageCommand.ExecuteAsync(received);

        // Assert
        sut.LockedMessages.Should().ContainSingle()
            .Which.LockedUntil.Should().Be(renewedUntil);
    }

    [Fact]
    public void ClearSessionScope_RemovesActiveSessionSelection()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(25);

        var logSink = Substitute.For<ILogSink>();
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            logSink,
            () => "orders",
            () => null,
            () => true,
            () => false,
            () => 4,
            _ => { });

        sut.OpenSessionScope("session-a", knownTotalCount: 4);

        // Act
        sut.ClearSessionScope();

        // Assert
        sut.ScopedSessionId.Should().BeNull();
        sut.IsSessionScoped.Should().BeFalse();
    }

    [Fact]
    public async Task ClearSessionScope_ClearsVisibleStateAndResetsPagination()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync(
                "orders",
                null,
                Arg.Any<int>(),
                null,
                false,
                true,
                "session-a",
                Arg.Any<CancellationToken>())
            .Returns(
            [
                CreateMessage("msg-1", 1, DateTimeOffset.UtcNow.AddMinutes(-1)),
                CreateMessage("msg-2", 2, DateTimeOffset.UtcNow)
            ]);

        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(25);

        var logSink = Substitute.For<ILogSink>();
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            logSink,
            () => "orders",
            () => null,
            () => true,
            () => false,
            () => 4,
            _ => { });

        sut.OpenSessionScope("session-a", knownTotalCount: 4);
        await sut.LoadMessagesAsync();

        sut.SelectMessage(sut.Messages[0]);
        sut.ToggleMultiSelectMode();
        sut.ToggleMessageSelection(sut.Messages[0]);

        // Act
        sut.ClearSessionScope();

        // Assert
        sut.ScopedSessionId.Should().BeNull();
        sut.IsSessionScoped.Should().BeFalse();
        sut.Messages.Should().BeEmpty();
        sut.FilteredMessages.Should().BeEmpty();
        sut.SelectedMessages.Should().BeEmpty();
        sut.SelectedMessage.Should().BeNull();
        sut.Pagination.CurrentPage.Should().Be(1);
        sut.Pagination.CanGoNext.Should().BeFalse();
        sut.Pagination.CanGoPrevious.Should().BeFalse();
        sut.Pagination.HasPageInfo.Should().BeFalse();
        sut.Pagination.PageLabel.Should().BeEmpty();
        sut.Pagination.PageRangeText.Should().BeEmpty();
        sut.Pagination.PageDetailText.Should().BeNull();
        sut.CanLoadNextPage.Should().BeFalse();
        sut.CanLoadPreviousPage.Should().BeFalse();
    }

    [Fact]
    public async Task LoadMessagesAsync_WhenKnownTotalExists_SetsPagerDetailText()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync(
                "orders",
                null,
                Arg.Any<int>(),
                null,
                false,
                false,
                null,
                Arg.Any<CancellationToken>())
            .Returns(CreateMessages(1, 25));

        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(25);

        var logSink = Substitute.For<ILogSink>();
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            logSink,
            () => "orders",
            () => null,
            () => false,
            () => false,
            () => 60,
            _ => { });

        // Act
        await sut.LoadMessagesAsync();

        // Assert
        sut.Pagination.HasPageInfo.Should().BeTrue();
        sut.Pagination.PageLabel.Should().Be("Page 1");
        sut.Pagination.PageRangeText.Should().Be("Showing 1-25");
        sut.Pagination.PageDetailText.Should().Be("of 60 messages");
    }

    [Fact]
    public async Task LoadPreviousPage_WhenTotalUnknown_DoesNotUseCachedCountAsKnownTotal()
    {
        // Arrange
        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync(
                "orders",
                null,
                Arg.Any<int>(),
                Arg.Any<long?>(),
                false,
                false,
                null,
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var fromSequenceNumber = callInfo.ArgAt<long?>(3);
                return fromSequenceNumber switch
                {
                    null => CreateMessages(1, 25),
                    26 => CreateMessages(26, 25),
                    _ => Array.Empty<MessageInfo>()
                };
            });

        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(25);

        var logSink = Substitute.For<ILogSink>();
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            logSink,
            () => "orders",
            () => null,
            () => false,
            () => false,
            () => 0,
            _ => { });

        await sut.LoadMessagesAsync();
        await sut.LoadNextPageCommand.ExecuteAsync(null);

        // Act
        sut.LoadPreviousPageCommand.Execute(null);

        // Assert
        sut.Pagination.PageLabel.Should().Be("Page 1");
        sut.Pagination.PageRangeText.Should().Be("Showing 1-25");
        sut.Pagination.PageDetailText.Should().BeNull();
    }

    [Fact]
    public async Task LoadNextPageAsync_WhenCachedMessagesExceedFormerDefaultLimit_StillLoadsNextPage()
    {
        // Arrange
        const int pageSize = 25;
        const int pagesToLoad = 21;

        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync(
                "orders",
                null,
                Arg.Any<int>(),
                Arg.Any<long?>(),
                false,
                false,
                null,
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var fromSequenceNumber = callInfo.ArgAt<long?>(3);
                var startingSequenceNumber = fromSequenceNumber ?? 1;
                return startingSequenceNumber <= pagesToLoad * pageSize
                    ? CreateMessages(startingSequenceNumber, pageSize)
                    : Array.Empty<MessageInfo>();
            });

        var preferences = Substitute.For<IPreferencesService>();
        preferences.MessagesPerPage.Returns(pageSize);

        var logSink = Substitute.For<ILogSink>();
        var sut = new MessageOperationsViewModel(
            () => operations,
            preferences,
            logSink,
            () => "orders",
            () => null,
            () => false,
            () => false,
            () => 0,
            _ => { });

        await sut.LoadMessagesAsync();

        // Act
        for (var i = 2; i <= pagesToLoad; i++)
        {
            await sut.LoadNextPageCommand.ExecuteAsync(null);
        }

        // Assert
        sut.Pagination.CurrentPage.Should().Be(pagesToLoad);
        sut.Messages.Should().HaveCount(pageSize);
        sut.Messages[0].SequenceNumber.Should().Be(501);
    }

    [Fact]
    public async Task LoadMessagesAsync_WhenEntityChangesDuringLoad_ShowsOnlyTheNewEntity()
    {
        // Arrange - queue A answers only after queue B has been selected and loaded
        var releaseA = new TaskCompletionSource<IEnumerable<MessageInfo>>();
        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync("queue-a", null, 25, null, false, false, null, Arg.Any<CancellationToken>())
            .Returns(releaseA.Task);
        operations.PeekMessagesAsync("queue-b", null, 25, null, false, false, null, Arg.Any<CancellationToken>())
            .Returns([CreateMessage("from-b", 1, DateTimeOffset.UtcNow)]);
        var selected = "queue-a";
        var sut = CreateSut(operations, () => selected, () => null, () => false, () => false);

        // Act
        var loadA = sut.LoadMessagesAsync();
        selected = "queue-b";
        await sut.LoadMessagesAsync();
        releaseA.SetResult([CreateMessage("from-a", 1, DateTimeOffset.UtcNow)]);
        await loadA;

        // Assert
        sut.Messages.Should().ContainSingle().Which.MessageId.Should().Be("from-b");
        sut.IsLoadingMessages.Should().BeFalse();
    }

    [Fact]
    public async Task LoadMessagesAsync_WhenSameEntityIsAlreadyLoading_DoesNotLoadTwice()
    {
        var release = new TaskCompletionSource<IEnumerable<MessageInfo>>();
        var operations = Substitute.For<IServiceBusOperations>();
        operations.PeekMessagesAsync(default!, default, default, default, default).ReturnsForAnyArgs(release.Task);
        var sut = CreateSut(operations, () => "orders", () => null, () => false, () => false);

        var first = sut.LoadMessagesAsync();
        await sut.LoadMessagesAsync();
        release.SetResult([]);
        await first;

        await operations.ReceivedWithAnyArgs(1).PeekMessagesAsync(default!, default, default, default, default);
    }

    [Fact]
    public async Task LockedMessages_AreReleasedWhenAnotherEntityIsLoadedButNotOnRefresh()
    {
        // Arrange
        var receiver = new DisposableReceiver();
        var received = CreateReceivedMessage("msg-1", 10) with { SessionReceiverLease = new SessionReceiverLease(receiver, 1) };
        var operations = Substitute.For<IServiceBusOperations>();
        operations.ReceiveMessagesAsync("queue-a", null, 25, false, false, null, Arg.Any<CancellationToken>()).Returns([received]);
        var selected = "queue-a";
        var sut = CreateSut(operations, () => selected, () => null, () => false, () => false);
        await sut.ReceiveLockedMessagesAsync();

        // Act and assert
        await sut.LoadMessagesAsync();
        sut.LockedMessages.Should().ContainSingle();
        receiver.IsDisposed.Should().BeFalse();

        selected = "queue-b";
        await sut.LoadMessagesAsync();
        sut.LockedMessages.Should().BeEmpty();
        sut.SelectedLockedMessage.Should().BeNull();
        receiver.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task ReceiveLockedMessagesAsync_WhenSameEntityIsRefreshedMeanwhile_KeepsReceivedMessages()
    {
        var release = new TaskCompletionSource<IReadOnlyList<ReceivedMessageInfo>>();
        var operations = Substitute.For<IServiceBusOperations>();
        operations.ReceiveMessagesAsync("orders", null, 25, false, false, null, Arg.Any<CancellationToken>()).Returns(release.Task);
        var sut = CreateSut(operations, () => "orders", () => null, () => false, () => false);

        var receive = sut.ReceiveLockedMessagesAsync();
        await sut.LoadMessagesAsync();
        release.SetResult([CreateReceivedMessage("msg-1", 10)]);
        await receive;

        sut.LockedMessages.Should().ContainSingle();
    }

    [Fact]
    public async Task ReceiveLockedMessagesAsync_WhenSessionIsClosedDuringCleanup_DoesNotReceiveFromAnotherSession()
    {
        // Arrange
        var receiver = new DisposableReceiver();
        var held = CreateReceivedMessage("held", 1) with { SessionReceiverLease = new SessionReceiverLease(receiver, 1) };
        var operations = Substitute.For<IServiceBusOperations>();
        operations.ReceiveMessagesAsync(default!, default, default, default, default, default, default)
            .ReturnsForAnyArgs([held]);
        var sut = CreateSut(operations, () => "orders", () => null, () => false, () => true);
        sut.OpenSessionScope("session-a");
        await sut.ReceiveLockedMessagesAsync();
        operations.ClearReceivedCalls();
        receiver.DisposeGate = new TaskCompletionSource();

        // Act
        var receive = sut.ReceiveLockedMessagesAsync();
        sut.ClearSessionScope();
        receiver.DisposeGate.SetResult();
        await receive;

        // Assert
        await operations.DidNotReceiveWithAnyArgs()
            .ReceiveMessagesAsync(default!, default, default, default, default, default, default);
    }

    [Fact]
    public async Task ReceiveLockedMessagesAsync_WhenEntityChangesWhileOldLeaseIsReleased_DropsTheNewMessages()
    {
        // Arrange
        var oldReceiver = new DisposableReceiver();
        var newReceiver = new DisposableReceiver();
        var operations = Substitute.For<IServiceBusOperations>();
        operations.ReceiveMessagesAsync(default!, default, default, default, default, default, default).ReturnsForAnyArgs(
            [CreateReceivedMessage("old", 1) with { SessionReceiverLease = new SessionReceiverLease(oldReceiver, 1) }],
            [CreateReceivedMessage("new", 2) with { SessionReceiverLease = new SessionReceiverLease(newReceiver, 1) }]);
        var selected = "queue-a";
        var sut = CreateSut(operations, () => selected, () => null, () => false, () => true);
        await sut.ReceiveLockedMessagesAsync();
        oldReceiver.DisposeGate = new TaskCompletionSource();

        // Act
        var receive = sut.ReceiveLockedMessagesAsync();
        selected = "queue-b";
        await sut.LoadMessagesAsync();
        oldReceiver.DisposeGate.SetResult();
        await receive;

        // Assert
        sut.LockedMessages.Should().BeEmpty();
        newReceiver.IsDisposed.Should().BeTrue();
    }

    private sealed class DisposableReceiver : ServiceBusReceiver
    {
        public bool IsDisposed { get; private set; }
        public TaskCompletionSource? DisposeGate { get; set; }

        public override async ValueTask DisposeAsync()
        {
            if (DisposeGate != null)
            {
                await DisposeGate.Task;
            }

            IsDisposed = true;
        }
    }

    private static MessageInfo CreateMessage(string messageId, long sequenceNumber, DateTimeOffset enqueuedTime)
    {
        return new MessageInfo(
            messageId,
            null,
            null,
            $"body-{messageId}",
            enqueuedTime,
            null,
            sequenceNumber,
            0,
            "session-a",
            new Dictionary<string, object>());
    }

    private static IEnumerable<MessageInfo> CreateMessages(long startingSequenceNumber, int count)
    {
        return Enumerable.Range(0, count)
            .Select(offset => CreateMessage(
                $"msg-{startingSequenceNumber + offset}",
                startingSequenceNumber + offset,
                DateTimeOffset.UtcNow.AddMinutes(-(startingSequenceNumber + offset))))
            .ToArray();
    }
}
