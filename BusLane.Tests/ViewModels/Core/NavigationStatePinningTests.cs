namespace BusLane.Tests.ViewModels.Core;

using System.Collections.ObjectModel;
using BusLane.Models;
using BusLane.Services.Abstractions;
using BusLane.ViewModels.Core;
using FluentAssertions;

public class NavigationStatePinningTests
{
    [Fact]
    public void TogglePin_Queue_AddsScopedPinAndPersistsJson()
    {
        // Arrange
        var preferences = new TestPreferencesService();
        var sut = new NavigationState(preferences);
        sut.SetPinScope("workspace-a");
        var queue = CreateQueue("orders");

        // Act
        sut.TogglePin(queue);

        // Assert
        sut.IsPinned(queue).Should().BeTrue();
        sut.PinnedEntities.Should().ContainSingle(pin =>
            pin.WorkspaceId == "workspace-a" &&
            pin.Type == PinnedEntityType.Queue &&
            pin.Name == "orders");
        preferences.PinnedEntitiesJson.Should().Contain("orders");
        preferences.SaveCount.Should().Be(1);
    }

    [Fact]
    public void TogglePin_SelectedEntity_RaisesSelectedPinStateChanged()
    {
        // Arrange
        var preferences = new TestPreferencesService();
        var sut = new NavigationState(preferences);
        sut.SetPinScope("workspace-a");
        var queue = CreateQueue("orders");
        sut.SelectedEntity = queue;
        var changedProperties = new List<string?>();
        sut.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        // Act
        sut.TogglePin(queue);

        // Assert
        sut.IsSelectedEntityPinned.Should().BeTrue();
        changedProperties.Should().Contain(nameof(NavigationState.IsSelectedEntityPinned));
    }

    [Fact]
    public void SelectedEntity_WhenPinned_RaisesSelectedPinStateChanged()
    {
        // Arrange
        var preferences = new TestPreferencesService
        {
            PinnedEntitiesJson = """
                [{"WorkspaceId":"workspace-a","Type":"Queue","Name":"orders","TopicName":null}]
                """
        };
        var sut = new NavigationState(preferences);
        sut.SetPinScope("workspace-a");
        var queue = CreateQueue("orders");
        var changedProperties = new List<string?>();
        sut.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        // Act
        sut.SelectedEntity = queue;

        // Assert
        sut.IsSelectedEntityPinned.Should().BeTrue();
        changedProperties.Should().Contain(nameof(NavigationState.IsSelectedEntityPinned));
    }

    [Fact]
    public void TogglePin_PinnedQueue_RemovesScopedPinAndPersistsJson()
    {
        // Arrange
        var preferences = new TestPreferencesService
        {
            PinnedEntitiesJson = """
                [{"WorkspaceId":"workspace-a","Type":"Queue","Name":"orders","TopicName":null}]
                """
        };
        var sut = new NavigationState(preferences);
        sut.SetPinScope("workspace-a");
        var queue = CreateQueue("orders");

        // Act
        sut.TogglePin(queue);

        // Assert
        sut.IsPinned(queue).Should().BeFalse();
        sut.PinnedEntities.Should().BeEmpty();
        preferences.PinnedEntitiesJson.Should().Be("[]");
        preferences.SaveCount.Should().Be(1);
    }

    [Fact]
    public void FilteredQueues_WhenQueueIsPinned_PreservesSourceOrder()
    {
        // Arrange
        var preferences = new TestPreferencesService();
        var sut = new NavigationState(preferences);
        sut.SetPinScope("workspace-a");
        var alpha = CreateQueue("alpha");
        var beta = CreateQueue("beta");
        sut.Queues.Add(alpha);
        sut.Queues.Add(beta);
        sut.TogglePin(beta);

        // Act
        var result = sut.FilteredQueues.Select(queue => queue.Name);

        // Assert
        result.Should().Equal("alpha", "beta");
    }

    [Fact]
    public void FilteredTopics_WhenTopicIsPinned_PreservesSourceOrder()
    {
        // Arrange
        var preferences = new TestPreferencesService();
        var _sut = new NavigationState(preferences);
        _sut.SetPinScope("workspace-a");
        var alpha = CreateTopic("alpha");
        var beta = CreateTopic("beta");
        _sut.Topics.Add(alpha);
        _sut.Topics.Add(beta);
        _sut.TogglePin(beta);

        // Act
        var result = _sut.FilteredTopics.Select(topic => topic.Name);

        // Assert
        result.Should().Equal("alpha", "beta");
    }

    [Fact]
    public void SetPinScope_LoadsOnlyPinsForCurrentWorkspace()
    {
        // Arrange
        var preferences = new TestPreferencesService
        {
            PinnedEntitiesJson = """
                [
                  {"WorkspaceId":"workspace-a","Type":"Queue","Name":"orders","TopicName":null},
                  {"WorkspaceId":"workspace-b","Type":"Queue","Name":"billing","TopicName":null}
                ]
                """
        };
        var sut = new NavigationState(preferences);

        // Act
        sut.SetPinScope("workspace-b");

        // Assert
        sut.PinnedEntities.Should().ContainSingle(pin => pin.Name == "billing");
    }

    [Fact]
    public void TogglePin_Subscription_UsesTopicNameInIdentity()
    {
        // Arrange
        var preferences = new TestPreferencesService();
        var sut = new NavigationState(preferences);
        sut.SetPinScope("workspace-a");
        var subscription = new SubscriptionInfo("processor", "orders-topic", 1, 1, 0, null, false);

        // Act
        sut.TogglePin(subscription);

        // Assert
        sut.IsPinned(subscription).Should().BeTrue();
        sut.PinnedEntities.Should().ContainSingle(pin =>
            pin.Type == PinnedEntityType.Subscription &&
            pin.TopicName == "orders-topic" &&
            pin.Name == "processor");
    }

    [Fact]
    public void TogglePin_WhenSaveFails_RollsBackInMemoryPinState()
    {
        // Arrange
        var preferences = new TestPreferencesService { ThrowOnSave = true };
        var sut = new NavigationState(preferences);
        sut.SetPinScope("workspace-a");
        var queue = CreateQueue("orders");

        // Act
        var act = () => sut.TogglePin(queue);
        act.Should().Throw<InvalidOperationException>();
        sut.SetPinScope("workspace-a");

        // Assert
        sut.IsPinned(queue).Should().BeFalse();
        sut.PinnedEntities.Should().BeEmpty();
        preferences.PinnedEntitiesJson.Should().Be("[]");
    }

    [Fact]
    public void PinnedEntities_ShouldExposeReadOnlyCollection()
    {
        // Arrange
        var sut = new NavigationState(new TestPreferencesService());

        // Assert
        sut.PinnedEntities.Should().BeAssignableTo<ReadOnlyObservableCollection<PinnedEntity>>();
    }

    private static QueueInfo CreateQueue(string name) =>
        new(name, 1, 1, 0, 0, 1, null, false, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

    private static TopicInfo CreateTopic(string name) =>
        new(name, 1, 1, null, TimeSpan.FromMinutes(1));

    private sealed class TestPreferencesService : IPreferencesService
    {
        public bool ConfirmBeforeDelete { get; set; } = true;
        public bool ConfirmBeforePurge { get; set; } = true;
        public bool AutoRefreshMessages { get; set; }
        public int AutoRefreshIntervalSeconds { get; set; } = 30;
        public int DefaultMessageCount { get; set; } = 100;
        public int MessagesPerPage { get; set; } = 100;
        public bool ShowDeadLetterBadges { get; set; } = true;
        public bool ShowTopicActionButtons { get; set; } = true;
        public bool EnableMessagePreview { get; set; } = true;
        public bool ShowNavigationPanel { get; set; } = true;
        public bool ShowTerminalPanel { get; set; }
        public bool TerminalIsDocked { get; set; } = true;
        public double TerminalDockHeight { get; set; } = 260;
        public string? TerminalWindowBoundsJson { get; set; }
        public string Theme { get; set; } = "System";
        public string Design { get; set; } = "Classic";
        public int LiveStreamPollingIntervalSeconds { get; set; } = 1;
        public bool RestoreTabsOnStartup { get; set; } = true;
        public string OpenTabsJson { get; set; } = "[]";
        public string PinnedEntitiesJson { get; set; } = "[]";
        public bool HasSeenIntroduction { get; set; }
        public bool EnableTelemetry { get; set; }
        public bool AutoCheckForUpdates { get; set; } = true;
        public string? SkippedUpdateVersion { get; set; }
        public DateTime? UpdateRemindLaterDate { get; set; }
        public string? LastSeenVersion { get; set; }
        public string McpPermissionMode { get; set; } = nameof(BusLane.Models.Mcp.McpPermissionMode.ReadOnly);
        public bool McpAllowProductionWrites { get; set; }
        public bool McpAllowHeadlessWhenAppLocked { get; set; }
        public string? McpDefaultConnectionId { get; set; }
        public bool McpEnableDesktopBridge { get; set; }
        public int McpDesktopBridgePort { get; set; }
        public int SaveCount { get; private set; }
        public bool ThrowOnSave { get; init; }

        public event EventHandler? PreferencesChanged
        {
            add { }
            remove { }
        }

        public void Save()
        {
            if (ThrowOnSave)
            {
                throw new InvalidOperationException("Save failed");
            }

            SaveCount++;
        }

        public void Load()
        {
        }
    }
}
