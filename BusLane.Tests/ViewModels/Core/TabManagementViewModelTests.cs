namespace BusLane.Tests.ViewModels.Core;

using Azure.Core;
using BusLane.Models;
using BusLane.Models.Logging;
using BusLane.Services.Abstractions;
using BusLane.Services.Auth;
using BusLane.Services.ServiceBus;
using BusLane.Services.Storage;
using BusLane.ViewModels;
using BusLane.ViewModels.Core;
using FluentAssertions;
using NSubstitute;
using static BusLane.Services.Infrastructure.SafeJsonSerializer;

public class TabManagementViewModelTests
{
    private const string NamespaceId =
        "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ServiceBus/namespaces/orders";

    private readonly IServiceBusOperationsFactory _factory = Substitute.For<IServiceBusOperationsFactory>();
    private readonly IPreferencesService _preferences = Substitute.For<IPreferencesService>();
    private readonly IAzureAuthService _auth = Substitute.For<IAzureAuthService>();
    private readonly TabManagementViewModel _sut;

    public TabManagementViewModelTests()
    {
        _sut = new TabManagementViewModel(_factory, _preferences, Substitute.For<IConnectionStorageService>(),
            _auth, Substitute.For<ILogSink>(), _ => { });
    }

    [Fact]
    public void MoveTab_WithInactiveTab_PreservesSelectionAndSavesNewOrder()
    {
        // Arrange
        var first = new ConnectionTabViewModel("1", "Orders", "");
        var second = new ConnectionTabViewModel("2", "Billing", "");
        _sut.ConnectionTabs.Add(first);
        _sut.ConnectionTabs.Add(second);
        _sut.ActiveTab = first;

        // Act
        _sut.MoveTab(second, 0);

        // Assert
        _sut.ActiveTab.Should().BeSameAs(first);
        _sut.ConnectionTabs.Should().Equal(second, first);
        DeserializeList<TabSessionState>(_preferences.OpenTabsJson).OrderBy(t => t.TabOrder)
            .Select(t => t.TabId).Should().Equal("2", "1");
    }

    [Fact]
    public async Task CloseOtherTabsAsync_InactiveTarget_KeepsTargetAndDisposesOnlyClosedTabs()
    {
        // Arrange
        var first = Substitute.For<IConnectionStringOperations>();
        var second = Substitute.For<IConnectionStringOperations>();
        _factory.CreateFromConnectionString(Arg.Any<string>()).Returns(first, second);
        await _sut.OpenTabForConnectionAsync(new SavedConnection { Name = "Orders" });
        var keep = _sut.ActiveTab!;
        await _sut.OpenTabForConnectionAsync(new SavedConnection { Name = "Billing" });

        // Act
        await _sut.CloseOtherTabsAsync(keep);

        // Assert
        _sut.ConnectionTabs.Should().ContainSingle().Which.Should().BeSameAs(keep);
        _sut.ActiveTab.Should().BeSameAs(keep);
        await second.Received(1).DisposeAsync();
        await first.DidNotReceive().DisposeAsync();
        await _sut.CloseAllTabsAsync();
        await first.Received(1).DisposeAsync();
        _sut.ActiveTab.Should().BeNull();
        _sut.HasActiveTabs.Should().BeFalse();
    }

    [Fact]
    public async Task ReconnectTabAsync_FailedSavedConnection_RetriesInPlaceWithoutExposingSecrets()
    {
        // Arrange
        var operations = Substitute.For<IConnectionStringOperations>();
        _factory.CreateFromConnectionString(Arg.Any<string>())
            .Returns(_ => throw new InvalidOperationException("Unavailable"), _ => operations);
        await _sut.OpenTabForConnectionAsync(SavedConnection.Create("Orders",
            "Endpoint=sb://orders.example/;SharedAccessKey=secret", ConnectionType.Namespace,
            environment: ConnectionEnvironment.Production));
        var tab = _sut.ActiveTab!;
        tab.IsConnected.Should().BeFalse();
        tab.TabDescription.Should().Contain("Disconnected").And.Contain("PROD").And.NotContain("secret");

        // Act
        await _sut.ReconnectTabAsync(tab);

        // Assert
        _sut.ConnectionTabs.Should().ContainSingle().Which.Should().BeSameAs(tab);
        tab.IsConnected.Should().BeTrue();
        tab.TabDescription.Should().Contain("Connected").And.Contain("orders.example");
        tab.Operations.Should().BeSameAs(operations);
    }

    [Fact]
    public async Task ReconnectTabAsync_AzureTab_ReplacesOperationsAndPreservesFilters()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        _auth.Credential.Returns(credential);
        var first = Substitute.For<IAzureCredentialOperations>();
        var second = Substitute.For<IAzureCredentialOperations>();
        _factory.CreateFromAzureCredential(Arg.Any<string>(), NamespaceId, credential).Returns(first, second);
        await _sut.OpenTabForNamespaceAsync(new ServiceBusNamespace(
            NamespaceId, "orders", "rg", "sub-1", "westeurope", "orders.servicebus.windows.net"));
        var tab = _sut.ActiveTab!;
        tab.Navigation.EntityFilter = "shipped";

        // Act
        await _sut.ReconnectTabAsync(tab);

        // Assert
        await first.Received(1).DisposeAsync();
        tab.Operations.Should().BeSameAs(second);
        tab.Navigation.EntityFilter.Should().Be("shipped");
        tab.IsLoading.Should().BeFalse();
    }

    [Fact]
    public async Task RestoreTabSessionAsync_WhenSignedIn_ReopensAzureTabsAndKeepsThemInSession()
    {
        // Arrange
        var preferences = Substitute.For<IPreferencesService>();
        preferences.RestoreTabsOnStartup.Returns(true);
        preferences.OpenTabsJson = Serialize(new List<TabSessionState>
        {
            new() { TabId = "tab-1", Mode = ConnectionMode.AzureAccount, NamespaceId = NamespaceId, TabOrder = 0 }
        });
        var auth = Substitute.For<IAzureAuthService>();
        auth.Credential.Returns(Substitute.For<TokenCredential>());
        var azureResources = Substitute.For<IAzureResourceService>();
        azureResources.GetNamespacesAsync("sub-1", Arg.Any<CancellationToken>()).Returns([
            new ServiceBusNamespace(NamespaceId, "orders", "rg", "sub-1", "westeurope", "orders.servicebus.windows.net")
        ]);
        var operations = Substitute.For<IAzureCredentialOperations>();
        operations.GetQueuesAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<QueueInfo>());
        operations.GetTopicsAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<TopicInfo>());
        var operationsFactory = Substitute.For<IServiceBusOperationsFactory>();
        operationsFactory.CreateFromAzureCredential(Arg.Any<string>(), NamespaceId, Arg.Any<TokenCredential>())
            .Returns(operations);
        var sut = new TabManagementViewModel(
            operationsFactory,
            preferences,
            Substitute.For<IConnectionStorageService>(),
            auth,
            Substitute.For<ILogSink>(),
            _ => { },
            azureResources: azureResources);

        // Act
        await sut.RestoreTabSessionAsync();

        // Assert
        sut.ConnectionTabs.Should().ContainSingle(tab => tab.Mode == ConnectionMode.AzureAccount);
        DeserializeList<TabSessionState>(preferences.OpenTabsJson)
            .Should().ContainSingle(state => state.NamespaceId == NamespaceId);
    }
}
