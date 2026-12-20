namespace BusLane.ViewModels.Core;

using System.Collections.ObjectModel;
using BusLane.Models;
using BusLane.Models.Logging;
using BusLane.Services.Abstractions;
using BusLane.Services.Auth;
using BusLane.Services.Infrastructure;
using BusLane.Services.ServiceBus;
using BusLane.Services.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using static BusLane.Services.Infrastructure.SafeJsonSerializer;

/// <summary>
/// Manages connection tabs: create, close, switch, and persist session state.
/// </summary>
public partial class TabManagementViewModel : ViewModelBase
{
    private readonly IServiceBusOperationsFactory _operationsFactory;
    private readonly IPreferencesService _preferencesService;
    private readonly IConnectionStorageService _connectionStorage;
    private readonly IAzureAuthService _auth;
    private readonly ILogSink _logSink;
    private readonly ICorrelationMessageCatalog? _correlationCatalog;
    private readonly IAzureResourceService? _azureResources;
    private readonly Action<ConnectionTabViewModel?> _activeTabChanged;
    private CancellationTokenSource? _saveSessionCts;
    private string _lastSavedTabsJson;
    private bool _isRestoringSession;
    private const int SaveSessionDebounceMilliseconds = 500;

    public ObservableCollection<ConnectionTabViewModel> ConnectionTabs { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveTabs))]
    private ConnectionTabViewModel? _activeTab;

    public bool HasActiveTabs => ConnectionTabs.Count > 0;

    public TabManagementViewModel(
        IServiceBusOperationsFactory operationsFactory,
        IPreferencesService preferencesService,
        IConnectionStorageService connectionStorage,
        IAzureAuthService auth,
        ILogSink logSink,
        Action<ConnectionTabViewModel?> activeTabChanged,
        ICorrelationMessageCatalog? correlationCatalog = null,
        IAzureResourceService? azureResources = null)
    {
        _operationsFactory = operationsFactory;
        _preferencesService = preferencesService;
        _connectionStorage = connectionStorage;
        _auth = auth;
        _logSink = logSink;
        _activeTabChanged = activeTabChanged;
        _correlationCatalog = correlationCatalog;
        _azureResources = azureResources;
        _lastSavedTabsJson = _preferencesService.OpenTabsJson;
    }

    /// <summary>
    /// Opens a new tab for given saved connection.
    /// </summary>
    public async Task OpenTabForConnectionAsync(SavedConnection connection)
    {
        _logSink.Log(new LogEntry(
            DateTime.UtcNow,
            LogSource.Application,
            LogLevel.Info,
            $"Opening tab for connection '{connection.Name}'"));

        var tab = new ConnectionTabViewModel(
            Guid.NewGuid().ToString(),
            connection.Name,
            connection.Endpoint ?? "",
            _preferencesService,
            _logSink,
            _correlationCatalog);

        ConnectionTabs.Add(tab);
        ActiveTab = tab;
        OnPropertyChanged(nameof(HasActiveTabs));

        try
        {
            await tab.ConnectWithConnectionStringAsync(connection, _operationsFactory);
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Info,
                $"Opened tab '{tab.TabTitle}' (connection string mode)"));
        }
        catch (Exception ex)
        {
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Error,
                $"Failed to open tab for connection '{connection.Name}'",
                ex.Message));
            _activeTabChanged?.Invoke(ActiveTab);
        }
    }

    /// <summary>
    /// Opens a new tab for given Azure namespace.
    /// </summary>
    public async Task OpenTabForNamespaceAsync(ServiceBusNamespace ns)
    {
        if (_auth.Credential == null)
        {
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Warning,
                $"Cannot open tab for namespace '{ns.Name}' - Azure credential is not available"));
            return;
        }

        _logSink.Log(new LogEntry(
            DateTime.UtcNow,
            LogSource.Application,
            LogLevel.Info,
            $"Opening tab for namespace '{ns.Name}'"));

        var tab = new ConnectionTabViewModel(
            Guid.NewGuid().ToString(),
            ns.Name,
            ns.Endpoint,
            _preferencesService,
            _logSink,
            _correlationCatalog);

        ConnectionTabs.Add(tab);
        ActiveTab = tab;
        OnPropertyChanged(nameof(HasActiveTabs));

        try
        {
            await tab.ConnectWithAzureCredentialAsync(ns, _auth.Credential, _operationsFactory);
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Info,
                $"Opened tab '{tab.TabTitle}' (Azure mode)"));
        }
        catch (Exception ex)
        {
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Error,
                $"Failed to open tab for namespace '{ns.Name}'",
                ex.Message));
            _activeTabChanged?.Invoke(ActiveTab);
        }
    }

    /// <summary>
    /// Looks up a saved Azure namespace by its resource ID, listing each Azure subscription at most once.
    /// Returns null when not signed in or the namespace no longer exists.
    /// </summary>
    private async Task<ServiceBusNamespace?> FindAzureNamespaceAsync(
        string namespaceId,
        Dictionary<string, IReadOnlyList<ServiceBusNamespace>> namespacesBySubscription)
    {
        if (_azureResources == null || _auth.Credential == null)
        {
            return null;
        }

        // Resource IDs look like /subscriptions/{id}/resourceGroups/{rg}/providers/Microsoft.ServiceBus/namespaces/{name}
        var segments = namespaceId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(segments, s => s.Equals("subscriptions", StringComparison.OrdinalIgnoreCase));
        if (index < 0 || index + 1 >= segments.Length)
        {
            return null;
        }

        var subscriptionId = segments[index + 1];
        try
        {
            if (!namespacesBySubscription.TryGetValue(subscriptionId, out var namespaces))
            {
                namespaces = (await _azureResources.GetNamespacesAsync(subscriptionId)).ToList();
                namespacesBySubscription[subscriptionId] = namespaces;
            }

            return namespaces.FirstOrDefault(ns => string.Equals(ns.Id, namespaceId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Warning,
                $"Could not restore Azure tab for '{namespaceId}'",
                ex.Message));
            return null;
        }
    }

    /// <summary>
    /// Closes specified tab.
    /// </summary>
    public async Task CloseTabAsync(string tabId)
    {
        var tab = ConnectionTabs.FirstOrDefault(t => t.TabId == tabId);
        if (tab == null)
        {
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Debug,
                $"Close tab skipped - tab '{tabId}' was not found"));
            return;
        }

        _logSink.Log(new LogEntry(
            DateTime.UtcNow,
            LogSource.Application,
            LogLevel.Info,
            $"Closing tab '{tab.TabTitle}'"));

        var index = ConnectionTabs.IndexOf(tab);
        ConnectionTabs.Remove(tab);
        OnPropertyChanged(nameof(HasActiveTabs));

        if (ConnectionTabs.Count == 0)
        {
            ActiveTab = null;
        }
        else if (ActiveTab == tab)
        {
            var newIndex = Math.Min(index, ConnectionTabs.Count - 1);
            ActiveTab = ConnectionTabs[newIndex];
        }
        else if (!_isRestoringSession)
        {
            ScheduleSaveTabSession();
        }

        await tab.DisconnectAsync();

        _logSink.Log(new LogEntry(
            DateTime.UtcNow,
            LogSource.Application,
            LogLevel.Info,
            $"Closed tab '{tab.TabTitle}'. Remaining tab count: {ConnectionTabs.Count}"));
    }

    /// <summary>Moves a tab without changing the selected connection.</summary>
    public void MoveTab(ConnectionTabViewModel tab, int index)
    {
        var oldIndex = ConnectionTabs.IndexOf(tab);
        if (oldIndex < 0 || index < 0 || index >= ConnectionTabs.Count || oldIndex == index)
            return;

        ConnectionTabs.Move(oldIndex, index);
        SaveTabSession();
    }

    /// <summary>Closes all tabs except the one whose menu was opened.</summary>
    [RelayCommand]
    public async Task CloseOtherTabsAsync(ConnectionTabViewModel keep)
    {
        if (!ConnectionTabs.Contains(keep)) return;

        ActiveTab = keep;
        foreach (var tab in ConnectionTabs.Where(t => t != keep).ToArray())
            await CloseTabAsync(tab.TabId);
    }

    /// <summary>Closes the current set of tabs, releasing each connection.</summary>
    [RelayCommand]
    public async Task CloseAllTabsAsync()
    {
        foreach (var tab in ConnectionTabs.ToArray())
            await CloseTabAsync(tab.TabId);
    }

    /// <summary>Retries the original connection in its existing tab and restores its workspace.</summary>
    [RelayCommand]
    public async Task ReconnectTabAsync(ConnectionTabViewModel tab)
    {
        if (tab.IsLoading || !ConnectionTabs.Contains(tab)) return;

        var connection = tab.SavedConnection;
        var ns = tab.Namespace;
        var credential = _auth.Credential;
        if (connection == null && (ns == null || credential == null))
        {
            tab.StatusMessage = "Sign in to Azure to reconnect.";
            return;
        }

        var state = tab.CreateSessionState(ConnectionTabs.IndexOf(tab));
        tab.IsLoading = true;
        try
        {
            await tab.DisconnectAsync();
            if (!ConnectionTabs.Contains(tab)) return;

            if (connection != null)
                await tab.ConnectWithConnectionStringAsync(connection, _operationsFactory);
            else if (ns != null && credential != null)
                await tab.ConnectWithAzureCredentialAsync(ns, credential, _operationsFactory);

            tab.ApplySessionState(state);
            ScheduleSaveTabSession();
        }
        catch (Exception)
        {
            tab.StatusMessage = $"Could not reconnect to {tab.TabTitle}. Check the connection and try again.";
        }
        finally
        {
            tab.IsLoading = false;
        }
    }

    /// <summary>
    /// Switches to specified tab.
    /// </summary>
    public void SwitchToTab(string tabId)
    {
        var tab = ConnectionTabs.FirstOrDefault(t => t.TabId == tabId);
        if (tab != null)
        {
            ActiveTab = tab;
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Debug,
                $"Switched to tab '{tab.TabTitle}'"));
        }
    }

    /// <summary>
    /// Closes currently active tab.
    /// </summary>
    public async Task CloseActiveTabAsync()
    {
        if (ActiveTab != null)
        {
            await CloseTabAsync(ActiveTab.TabId);
        }
    }

    /// <summary>
    /// Switches to next tab in list.
    /// </summary>
    public void NextTab()
    {
        if (ConnectionTabs.Count <= 1) return;

        var currentIndex = ActiveTab != null ? ConnectionTabs.IndexOf(ActiveTab) : -1;
        var nextIndex = (currentIndex + 1) % ConnectionTabs.Count;
        ActiveTab = ConnectionTabs[nextIndex];
        _logSink.Log(new LogEntry(
            DateTime.UtcNow,
            LogSource.Application,
            LogLevel.Debug,
            $"Switched to next tab '{ActiveTab?.TabTitle}'"));
    }

    /// <summary>
    /// Switches to previous tab in list.
    /// </summary>
    public void PreviousTab()
    {
        if (ConnectionTabs.Count <= 1) return;

        var currentIndex = ActiveTab != null ? ConnectionTabs.IndexOf(ActiveTab) : 0;
        var prevIndex = currentIndex <= 0 ? ConnectionTabs.Count - 1 : currentIndex - 1;
        ActiveTab = ConnectionTabs[prevIndex];
        _logSink.Log(new LogEntry(
            DateTime.UtcNow,
            LogSource.Application,
            LogLevel.Debug,
            $"Switched to previous tab '{ActiveTab?.TabTitle}'"));
    }

    /// <summary>
    /// Switches to a tab by its 1-based index.
    /// </summary>
    public void SwitchToTabByIndex(int index)
    {
        var zeroBasedIndex = index - 1;
        if (zeroBasedIndex >= 0 && zeroBasedIndex < ConnectionTabs.Count)
        {
            ActiveTab = ConnectionTabs[zeroBasedIndex];
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Debug,
                $"Switched to tab {index}: '{ActiveTab?.TabTitle}'"));
        }
    }

    /// <summary>
    /// Saves current tab session to preferences.
    /// </summary>
    public void SaveTabSession()
    {
        try
        {
            var states = ConnectionTabs.Select((tab, index) => tab.CreateSessionState(index)).ToList();

            var openTabsJson = Serialize(states);
            if (string.Equals(openTabsJson, _lastSavedTabsJson, StringComparison.Ordinal))
            {
                return;
            }

            _lastSavedTabsJson = openTabsJson;
            _preferencesService.OpenTabsJson = openTabsJson;
            _ = Task.Run(() =>
            {
                try
                {
                    _preferencesService.Save();
                }
                catch (Exception ex)
                {
                    _logSink.Log(new LogEntry(
                        DateTime.UtcNow,
                        LogSource.Application,
                        LogLevel.Warning,
                        "Failed to persist tab session",
                        ex.Message));
                }
            });

            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Debug,
                $"Saved tab session with {states.Count} tab(s)"));
        }
        catch (Exception ex)
        {
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Warning,
                "Failed to save tab session",
                ex.Message));
        }
    }

    /// <summary>
    /// Restores tabs from saved session.
    /// </summary>
    public async Task RestoreTabSessionAsync()
    {
        if (!_preferencesService.RestoreTabsOnStartup)
        {
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Debug,
                "Restore tab session skipped - disabled in preferences"));
            return;
        }

        try
        {
            _isRestoringSession = true;
            var states = Deserialize<List<TabSessionState>>(_preferencesService.OpenTabsJson);
            if (states == null || states.Count == 0)
            {
                _logSink.Log(new LogEntry(
                    DateTime.UtcNow,
                    LogSource.Application,
                    LogLevel.Debug,
                    "No saved tab session found"));
                return;
            }

            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Info,
                $"Restoring {states.Count} tab(s) from previous session"));

            var namespacesBySubscription = new Dictionary<string, IReadOnlyList<ServiceBusNamespace>>(StringComparer.OrdinalIgnoreCase);
            foreach (var state in states.OrderBy(s => s.TabOrder))
            {
                if (state.Mode == ConnectionMode.ConnectionString && state.ConnectionId != null)
                {
                    var connection = await _connectionStorage.GetConnectionAsync(state.ConnectionId);
                    if (connection != null)
                    {
                        await OpenTabForConnectionAsync(connection);
                        ActiveTab?.ApplySessionState(state);
                    }
                }
                else if (state.Mode == ConnectionMode.AzureAccount && state.NamespaceId != null)
                {
                    var ns = await FindAzureNamespaceAsync(state.NamespaceId, namespacesBySubscription);
                    if (ns != null)
                    {
                        await OpenTabForNamespaceAsync(ns);
                        ActiveTab?.ApplySessionState(state);
                    }
                }
            }

            SaveTabSession();

            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Info,
                "Tab session restore completed"));
        }
        catch (Exception ex)
        {
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.Application,
                LogLevel.Warning,
                "Failed to restore tab session",
                ex.Message));
        }
        finally
        {
            _isRestoringSession = false;
        }
    }

    partial void OnActiveTabChanged(ConnectionTabViewModel? value)
    {
        _activeTabChanged?.Invoke(value);

        if (!_isRestoringSession)
        {
            ScheduleSaveTabSession();
        }
    }

    private void ScheduleSaveTabSession()
    {
        _saveSessionCts?.Cancel();
        _saveSessionCts?.Dispose();

        var cts = new CancellationTokenSource();
        _saveSessionCts = cts;
        _ = SaveTabSessionDebouncedAsync(cts.Token);
    }

    private async Task SaveTabSessionDebouncedAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(SaveSessionDebounceMilliseconds, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ct.IsCancellationRequested)
        {
            SaveTabSession();
        }
    }
}
