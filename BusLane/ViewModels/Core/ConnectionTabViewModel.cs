namespace BusLane.ViewModels.Core;

// BusLane/ViewModels/Core/ConnectionTabViewModel.cs
using System.Collections.ObjectModel;

using BusLane.Models;
using BusLane.Models.Dashboard;
using BusLane.Models.Logging;
using BusLane.Services.Abstractions;
using BusLane.Services.ServiceBus;
using Azure.Core;
using CommunityToolkit.Mvvm.ComponentModel;

/// <summary>
/// Represents a single connection tab with its own navigation state and message operations.
/// Each tab encapsulates a complete connection to a Service Bus namespace.
/// </summary>
public partial class ConnectionTabViewModel : ViewModelBase
{
    private readonly IPreferencesService _preferencesService;
    private readonly ILogSink _logSink;
    private readonly ICorrelationMessageCatalog? _correlationCatalog;

    // Identity
    [ObservableProperty] private string _tabId;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TabDescription))] private string _tabTitle;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TabDescription))] private string _tabSubtitle;
    [ObservableProperty] private ConnectionMode _mode = ConnectionMode.None;

    // State
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TabDescription))] private bool _isLoading;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TabDescription))] private bool _isConnected;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isEntityPaneVisible = true;
    [ObservableProperty] private NamespaceWorkspaceMode _workspaceMode = NamespaceWorkspaceMode.Entity;
    [ObservableProperty] private NamespaceOverviewSection _overviewSection = NamespaceOverviewSection.Home;
    [ObservableProperty] private NamespaceNavigationRequest? _currentDestination;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private ConnectionHealthReport _connectionHealth = new(ConnectionHealthState.Healthy, "Connection healthy");

    // Composed components
    public NavigationState Navigation { get; }
    public MessageOperationsViewModel MessageOps { get; }
    public SessionInspectorViewModel SessionInspector { get; }
    public ObservableCollection<RecentEntityDestination> RecentDestinations { get; } = [];

    // Connection resources (set after connection)
    private IServiceBusOperations? _operations;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(TabDescription))]
    private SavedConnection? _savedConnection;

    [ObservableProperty]
    private ServiceBusNamespace? _namespace;

    /// <summary>Full tab label for tooltips and assistive technology.</summary>
    public string TabDescription
    {
        get
        {
            var environment = SavedConnection is { HasEnvironment: true } connection
                ? $" ({connection.EnvironmentDisplayName})" : "";
            var status = IsLoading ? (IsConnected ? "Refreshing" : "Connecting")
                : IsConnected ? "Connected" : "Disconnected";
            return $"{TabTitle}{environment} · {status}\n{TabSubtitle}".TrimEnd();
        }
    }

    public ConnectionTabViewModel(string tabId, string tabTitle, string tabSubtitle)
        : this(tabId, tabTitle, tabSubtitle, null!, null!)
    {
    }

    public ConnectionTabViewModel(
        string tabId,
        string tabTitle,
        string tabSubtitle,
        IPreferencesService preferencesService,
        ILogSink logSink,
        ICorrelationMessageCatalog? correlationCatalog = null)
    {
        _tabId = tabId;
        _tabTitle = tabTitle;
        _tabSubtitle = tabSubtitle;
        _preferencesService = preferencesService ?? new DummyPreferencesService();
        _logSink = logSink;
        _correlationCatalog = correlationCatalog;

        Navigation = new NavigationState(_preferencesService);

        MessageOps = new MessageOperationsViewModel(
            () => _operations,
            _preferencesService,
            logSink,
            () => Navigation.CurrentEntityName,
            () => Navigation.CurrentSubscriptionName,
            () => Navigation.CurrentEntityRequiresSession,
            () => Navigation.ShowDeadLetter,
            () => GetKnownMessageCount(),
            msg => StatusMessage = msg,
            _correlationCatalog,
            GetCorrelationSourceContext);

        SessionInspector = new SessionInspectorViewModel(
            () => _operations,
            MessageOps,
            logSink,
            () => Navigation.CurrentEntityName,
            () => Navigation.CurrentSubscriptionName,
            () => Navigation.CurrentEntityRequiresSession,
            index => Navigation.SelectedMessageTabIndex = index,
            msg => StatusMessage = msg);
    }

    private CorrelationSourceContext? GetCorrelationSourceContext()
    {
        var entityName = Navigation.CurrentEntityName;
        if (string.IsNullOrWhiteSpace(entityName))
        {
            return null;
        }

        var subscriptionName = Navigation.CurrentSubscriptionName;
        var namespaceName = SavedConnection?.Endpoint ?? Namespace?.Name ?? TabSubtitle;
        return new CorrelationSourceContext(
            namespaceName,
            SavedConnection?.Environment ?? ConnectionEnvironment.None,
            subscriptionName ?? entityName,
            subscriptionName == null ? "Queue" : "Subscription",
            subscriptionName == null ? null : entityName,
            subscriptionName);
    }

    /// <summary>
    /// Gets the current operations instance for this tab.
    /// </summary>
    public IServiceBusOperations? Operations => _operations;


    /// <summary>
    /// Connects to a Service Bus namespace using a saved connection string.
    /// </summary>
    public async Task ConnectWithConnectionStringAsync(
        SavedConnection connection,
        IServiceBusOperationsFactory operationsFactory)
    {
        IsLoading = true;
        StatusMessage = $"Connecting to {connection.Name}...";
        LogActivity(LogLevel.Info, $"Tab '{TabTitle}': connecting with saved connection '{connection.Name}'");

        try
        {
            SavedConnection = connection;
            _operations = operationsFactory.CreateFromConnectionString(connection.ConnectionString);
            Mode = ConnectionMode.ConnectionString;

            TabTitle = connection.Name;
            TabSubtitle = connection.Endpoint ?? "";

            await LoadEntitiesAsync(connection);
            Navigation.SetPinScope(connection.Id ?? connection.Name);

            IsConnected = true;
            ResetWorkspace();
            StatusMessage = "Connected";
            ConnectionHealth = new ConnectionHealthReport(ConnectionHealthState.Healthy, "Connection healthy");
            LogActivity(LogLevel.Info, $"Tab '{TabTitle}': connection established");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Connection failed: {ex.Message}";
            await ReleaseOperationsAsync();
            // Keep the target for an in-place retry from the tab menu.
            Mode = ConnectionMode.None;
            LogActivity(LogLevel.Error, $"Tab '{TabTitle}': connection failed", ex.Message);
            throw;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// Connects to a Service Bus namespace using Azure credentials.
    /// </summary>
    public async Task ConnectWithAzureCredentialAsync(
        ServiceBusNamespace ns,
        TokenCredential credential,
        IServiceBusOperationsFactory operationsFactory)
    {
        IsLoading = true;
        StatusMessage = $"Connecting to {ns.Name}...";
        LogActivity(LogLevel.Info, $"Tab '{TabTitle}': connecting to namespace '{ns.Name}' with Azure credential");

        try
        {
            Namespace = ns;
            Navigation.SelectedNamespace = ns;
            Navigation.SetPinScope(ns.Id);
            _operations = operationsFactory.CreateFromAzureCredential(ns.Endpoint, ns.Id, credential);
            Mode = ConnectionMode.AzureAccount;

            TabTitle = ns.Name;
            TabSubtitle = ns.Endpoint;

            await LoadNamespaceEntitiesAsync();

            IsConnected = true;
            ResetWorkspace();
            StatusMessage = "Connected";
            ConnectionHealth = new ConnectionHealthReport(ConnectionHealthState.Healthy, "Connection healthy");
            LogActivity(LogLevel.Info, $"Tab '{TabTitle}': Azure connection established");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Connection failed: {ex.Message}";
            await ReleaseOperationsAsync();
            // Keep the target for an in-place retry from the tab menu.
            Mode = ConnectionMode.None;
            LogActivity(LogLevel.Error, $"Tab '{TabTitle}': Azure connection failed", ex.Message);
            throw;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// Disconnects from the current Service Bus namespace.
    /// </summary>
    public async Task DisconnectAsync()
    {
        var tabTitle = TabTitle;

        await ReleaseOperationsAsync();
        SavedConnection = null;
        Namespace = null;
        Mode = ConnectionMode.None;
        IsConnected = false;
        ResetWorkspace();

        Navigation.Clear();
        MessageOps.Clear();
        SessionInspector.Clear();

        StatusMessage = "Disconnected";
        ConnectionHealth = new ConnectionHealthReport(ConnectionHealthState.Degraded, "Disconnected");
        LogActivity(LogLevel.Info, $"Tab '{tabTitle}': disconnected");
    }

    // Disposing closes the Azure-mode client and returns pooled connection-string clients.
    // A failed dispose is only logged, so callers still finish their cleanup and keep their own error.
    private async Task ReleaseOperationsAsync()
    {
        var operations = _operations;
        _operations = null;
        if (operations == null)
        {
            return;
        }

        try
        {
            await operations.DisposeAsync();
        }
        catch (Exception ex)
        {
            LogActivity(LogLevel.Warning, $"Tab '{TabTitle}': failed to release connection", ex.Message);
        }
    }

    /// <summary>Records a successful destination for namespace-local quick access.</summary>
    public void RecordRecentDestination(NamespaceNavigationRequest request)
    {
        var existing = RecentDestinations.FirstOrDefault(item => item.Request == request);
        if (existing is not null)
        {
            RecentDestinations.Remove(existing);
        }

        RecentDestinations.Insert(0, new RecentEntityDestination(request, DateTimeOffset.UtcNow));
        while (RecentDestinations.Count > 5)
        {
            RecentDestinations.RemoveAt(RecentDestinations.Count - 1);
        }
    }

    private void ResetWorkspace()
    {
        WorkspaceMode = NamespaceWorkspaceMode.Entity;
        OverviewSection = NamespaceOverviewSection.Home;
        CurrentDestination = null;
        RecentDestinations.Clear();
    }

    private async Task LoadEntitiesAsync(SavedConnection connection, CancellationToken ct = default)
    {
        if (_operations == null) return;

        Navigation.Clear();

        if (connection.Type == ConnectionType.Namespace)
        {
            await LoadNamespaceEntitiesAsync(ct);
            LogActivity(LogLevel.Info, $"Tab '{TabTitle}': loaded namespace entities");
        }
        else if (connection.Type == ConnectionType.Queue && connection.EntityName != null)
        {
            var queueInfo = await _operations.GetQueueInfoAsync(connection.EntityName, ct);
            if (queueInfo != null)
            {
                Navigation.Queues.Add(queueInfo);
                Navigation.SelectedQueue = queueInfo;
                Navigation.SelectedEntity = queueInfo;
                LogActivity(LogLevel.Info, $"Tab '{TabTitle}': loaded queue '{queueInfo.Name}'");
            }
        }
        else if (connection.Type == ConnectionType.Topic && connection.EntityName != null)
        {
            var topicInfo = await _operations.GetTopicInfoAsync(connection.EntityName, ct);
            if (topicInfo != null)
            {
                Navigation.Topics.Add(topicInfo);
                Navigation.SelectedTopic = topicInfo;
                Navigation.SelectedEntity = topicInfo;

                var subs = await _operations.GetSubscriptionsAsync(connection.EntityName, ct);
                foreach (var sub in subs)
                    Navigation.TopicSubscriptions.Add(sub);

                LogActivity(LogLevel.Info, $"Tab '{TabTitle}': loaded topic '{topicInfo.Name}' with {Navigation.TopicSubscriptions.Count} subscription(s)");
            }
        }
    }

    private async Task LoadNamespaceEntitiesAsync(CancellationToken ct = default)
    {
        if (_operations == null) return;

        // Keep navigation namespace state in sync with the connected tab namespace.
        Navigation.SelectedNamespace = Namespace;

        var queues = await _operations.GetQueuesAsync(ct);
        foreach (var queue in queues)
            Navigation.Queues.Add(queue);

        var topics = await _operations.GetTopicsAsync(ct);
        foreach (var topic in topics)
            Navigation.Topics.Add(topic);

        StatusMessage = $"{Navigation.Queues.Count} queue(s), {Navigation.Topics.Count} topic(s)";
        LogActivity(
            LogLevel.Info,
            $"Tab '{TabTitle}': discovered {Navigation.Queues.Count} queue(s) and {Navigation.Topics.Count} topic(s)");
    }

    /// <summary>
    /// Refreshes entities and messages for this tab while preserving its connection mode.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_operations == null)
        {
            return;
        }

        IsLoading = true;
        StatusMessage = "Refreshing...";
        LogActivity(LogLevel.Info, $"Tab '{TabTitle}': refreshing");

        try
        {
            if (Mode == ConnectionMode.ConnectionString && SavedConnection != null)
            {
                await LoadEntitiesAsync(SavedConnection, ct);
            }
            else if (Mode == ConnectionMode.AzureAccount && Namespace != null)
            {
                Navigation.Clear();
                await LoadNamespaceEntitiesAsync(ct);
            }

            if (Navigation.CurrentEntityName == null)
            {
                MessageOps.Clear();
            }
            else
            {
                await MessageOps.LoadMessagesAsync(ct);
            }

            StatusMessage = "Refreshed successfully";
            LogActivity(LogLevel.Info, $"Tab '{TabTitle}': refresh completed");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error refreshing: {ex.Message}";
            LogActivity(LogLevel.Error, $"Tab '{TabTitle}': refresh failed", ex.Message);
            throw;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<ConnectionHealthReport> ProbeConnectionHealthAsync(CancellationToken ct = default)
    {
        if (_operations == null)
        {
            ConnectionHealth = new ConnectionHealthReport(ConnectionHealthState.Degraded, "No active connection");
            StatusMessage = ConnectionHealth.Summary;
            return ConnectionHealth;
        }

        try
        {
            ConnectionHealth = await _operations.CheckConnectionHealthAsync(ct);
        }
        catch (Exception ex)
        {
            ConnectionHealth = new ConnectionHealthReport(ConnectionHealthState.Degraded, ex.Message);
        }

        StatusMessage = ConnectionHealth.Summary;

        return ConnectionHealth;
    }

    public TabSessionState CreateSessionState(int tabOrder)
    {
        var selectedEntityName = !string.IsNullOrWhiteSpace(Navigation.CurrentSubscriptionName) &&
            !string.IsNullOrWhiteSpace(Navigation.CurrentEntityName)
                ? $"{Navigation.CurrentEntityName}/{Navigation.CurrentSubscriptionName}"
                : Navigation.CurrentEntityName;

        return new TabSessionState
        {
            TabId = TabId,
            Mode = Mode,
            ConnectionId = SavedConnection?.Id,
            NamespaceId = Namespace?.Id,
            SelectedEntityName = selectedEntityName,
            EntityFilter = Navigation.EntityFilter,
            MessageSearchText = MessageOps.MessageSearchText,
            ShowDeadLetter = Navigation.ShowDeadLetter,
            SelectedMessageTabIndex = Navigation.SelectedMessageTabIndex,
            ScopedSessionId = MessageOps.ScopedSessionId,
            SessionFilter = SessionInspector.SessionFilter,
            IsEntityPaneVisible = IsEntityPaneVisible,
            TabOrder = tabOrder
        };
    }

    public void ApplySessionState(TabSessionState state)
    {
        Navigation.EntityFilter = state.EntityFilter ?? string.Empty;
        Navigation.SelectedMessageTabIndex = state.SelectedMessageTabIndex;
        Navigation.ShowDeadLetter = state.ShowDeadLetter;
        MessageOps.MessageSearchText = state.MessageSearchText ?? string.Empty;
        IsEntityPaneVisible = state.IsEntityPaneVisible;

        if (!string.IsNullOrWhiteSpace(state.ScopedSessionId))
        {
            MessageOps.OpenSessionScope(state.ScopedSessionId);
        }

        SessionInspector.SessionFilter = state.SessionFilter ?? string.Empty;

        if (string.IsNullOrWhiteSpace(state.SelectedEntityName))
        {
            return;
        }

        var queue = Navigation.Queues.FirstOrDefault(q => q.Name == state.SelectedEntityName);
        if (queue != null)
        {
            Navigation.SelectedQueue = queue;
            Navigation.SelectedEntity = queue;
            return;
        }

        var topic = Navigation.Topics.FirstOrDefault(t => t.Name == state.SelectedEntityName);
        if (topic != null)
        {
            Navigation.SelectedTopic = topic;
            Navigation.SelectedEntity = topic;
            return;
        }

        var subscription = Navigation.TopicSubscriptions.FirstOrDefault(s =>
            s.TopicName == state.SelectedEntityName ||
            $"{s.TopicName}/{s.Name}" == state.SelectedEntityName);
        if (subscription != null)
        {
            Navigation.SelectedSubscription = subscription;
            Navigation.SelectedEntity = subscription;
        }
    }

    /// <summary>
    /// Gets the known total message count for the currently selected entity.
    /// Returns the dead letter count if viewing DLQ, otherwise the active message count.
    /// </summary>
    private long GetKnownMessageCount()
    {
        if (Navigation.ShowDeadLetter)
        {
            return Navigation.SelectedQueue?.DeadLetterCount
                ?? Navigation.SelectedSubscription?.DeadLetterCount
                ?? 0;
        }

        return Navigation.SelectedQueue?.ActiveMessageCount
            ?? Navigation.SelectedSubscription?.ActiveMessageCount
            ?? 0;
    }

    private void LogActivity(LogLevel level, string message, string? details = null)
    {
        _logSink?.Log(new LogEntry(
            DateTime.UtcNow,
            LogSource.Application,
            level,
            message,
            details));
    }

    // Minimal implementation for parameterless constructor
    #pragma warning disable CS0067 // Event is never used (required by interface but not needed in dummy implementation)
    private class DummyPreferencesService : IPreferencesService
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
        public string McpPermissionMode { get; set; } = nameof(Models.Mcp.McpPermissionMode.ReadOnly);
        public bool McpAllowProductionWrites { get; set; }
        public bool McpAllowHeadlessWhenAppLocked { get; set; }
        public string? McpDefaultConnectionId { get; set; }
        public bool McpEnableDesktopBridge { get; set; }
        public int McpDesktopBridgePort { get; set; }
        public event EventHandler? PreferencesChanged;
        public void Save() { }
        public void Load() { }
    }
#pragma warning restore CS0067
}
