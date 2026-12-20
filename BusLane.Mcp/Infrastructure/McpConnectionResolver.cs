namespace BusLane.Mcp.Infrastructure;

using System.Collections.Concurrent;
using BusLane.Models;
using BusLane.Services.Abstractions;
using BusLane.Services.Auth;
using BusLane.Services.ServiceBus;
using BusLane.Services.Storage;

/// <summary>
/// Sanitized summary of a saved connection safe to expose to AI clients.
/// </summary>
public sealed record SanitizedConnectionInfo(
    string Id,
    string Name,
    ConnectionType Type,
    string? Endpoint,
    string? EntityName,
    ConnectionEnvironment Environment,
    bool IsFavorite,
    bool IsNamespaceLevel,
    bool IsDefault);

/// <summary>
/// Resolved active Service Bus operations paired with connection metadata.
/// </summary>
public sealed record ResolvedMcpConnection(
    string Key,
    string Name,
    string Endpoint,
    ConnectionEnvironment Environment,
    ConnectionMode Mode,
    string? ConnectionId,
    string? NamespaceId,
    string? EntityName,
    bool IsNamespaceLevel,
    IServiceBusOperations Operations);

/// <summary>
/// Resolves BusLane saved connections and Azure RBAC namespaces into cached <see cref="IServiceBusOperations"/> instances.
/// </summary>
public interface IMcpConnectionResolver : IAsyncDisposable
{
    string? ActiveConnectionSelector { get; }
    void SetActiveConnection(string? selector);
    Task<IReadOnlyList<SanitizedConnectionInfo>> ListSavedConnectionsAsync(CancellationToken ct = default);
    Task<bool> EnsureAzureSignedInAsync(CancellationToken ct = default);
    Task<ResolvedMcpConnection> ResolveAsync(string? connection = null, CancellationToken ct = default);
}

public sealed class McpConnectionResolver : IMcpConnectionResolver
{
    private readonly IConnectionStorageService _connectionStorage;
    private readonly IServiceBusOperationsFactory _operationsFactory;
    private readonly IAzureAuthService _azureAuth;
    private readonly IAzureResourceService _azureResources;
    private readonly IPreferencesService _preferences;
    private readonly IDesktopBridgeClient _bridge;
    private readonly ConcurrentDictionary<string, IServiceBusOperations> _operationsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _authGate = new(1, 1);
    private string? _activeConnectionSelector;
    private bool _attemptedSilentAzureLogin;

    public string? ActiveConnectionSelector => _activeConnectionSelector;

    public McpConnectionResolver(
        IConnectionStorageService connectionStorage,
        IServiceBusOperationsFactory operationsFactory,
        IAzureAuthService azureAuth,
        IAzureResourceService azureResources,
        IPreferencesService preferences,
        IDesktopBridgeClient bridge,
        McpRuntimeOptions runtimeOptions)
    {
        _connectionStorage = connectionStorage;
        _operationsFactory = operationsFactory;
        _azureAuth = azureAuth;
        _azureResources = azureResources;
        _preferences = preferences;
        _bridge = bridge;
        _activeConnectionSelector = runtimeOptions.InitialConnection;
    }

    public void SetActiveConnection(string? selector)
    {
        _activeConnectionSelector = string.IsNullOrWhiteSpace(selector) ? null : selector.Trim();
    }

    public async Task<IReadOnlyList<SanitizedConnectionInfo>> ListSavedConnectionsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _preferences.Load();
        var connections = (await _connectionStorage.GetConnectionsAsync()).ToList();
        var defaultId = _preferences.McpDefaultConnectionId;

        return connections
            .OrderByDescending(c => c.IsFavorite)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new SanitizedConnectionInfo(
                c.Id,
                c.Name,
                c.Type,
                c.Endpoint,
                c.EntityName,
                c.Environment,
                c.IsFavorite,
                c.IsNamespaceLevel,
                string.Equals(c.Id, defaultId, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public async Task<bool> EnsureAzureSignedInAsync(CancellationToken ct = default)
    {
        if (_azureAuth.IsAuthenticated)
        {
            return true;
        }

        await _authGate.WaitAsync(ct);
        try
        {
            if (_azureAuth.IsAuthenticated)
            {
                return true;
            }

            if (_attemptedSilentAzureLogin)
            {
                return false;
            }

            _attemptedSilentAzureLogin = true;
            return await _azureAuth.TrySilentLoginAsync(ct);
        }
        finally
        {
            _authGate.Release();
        }
    }

    public async Task<ResolvedMcpConnection> ResolveAsync(string? connection = null, CancellationToken ct = default)
    {
        var resolved = await ResolveCoreAsync(connection, ct);
        McpToolExecutionContext.RecordTarget(resolved.Name, resolved.Environment);
        return resolved;
    }

    private async Task<ResolvedMcpConnection> ResolveCoreAsync(string? connection, CancellationToken ct)
    {
        var selector = string.IsNullOrWhiteSpace(connection)
            ? await ResolveDefaultSelectorAsync(ct)
            : connection.Trim();

        if (string.IsNullOrWhiteSpace(selector))
        {
            throw new McpToolException(
                "CONNECTION_REQUIRED",
                "No Service Bus connection was specified and no default or active connection is configured.",
                "Call list_connections or list_azure_namespaces, then pass connection='<name-or-id>' or call set_active_connection.");
        }

        if (selector.StartsWith("azure:", StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveAzureNamespaceAsync(selector["azure:".Length..].Trim(), ct);
        }

        var savedConnections = (await _connectionStorage.GetConnectionsAsync()).ToList();
        var saved = FindSavedConnection(savedConnections, selector);
        if (saved != null)
        {
            var key = $"saved:{saved.Id}";
            var ops = _operationsCache.GetOrAdd(key, _ => _operationsFactory.CreateFromConnectionString(saved.ConnectionString));
            return new ResolvedMcpConnection(
                key,
                saved.Name,
                saved.Endpoint ?? string.Empty,
                saved.Environment,
                ConnectionMode.ConnectionString,
                saved.Id,
                null,
                saved.EntityName,
                saved.IsNamespaceLevel,
                ops);
        }

        // Fall back to trying Azure namespace resolution by resource ID, name, or endpoint if authenticated.
        if (await EnsureAzureSignedInAsync(ct))
        {
            var azureResolved = await TryResolveAzureNamespaceAsync(selector, ct);
            if (azureResolved != null)
            {
                return azureResolved;
            }
        }

        throw new McpToolException(
            "CONNECTION_NOT_FOUND",
            $"Could not find a BusLane saved connection or Azure namespace matching '{selector}'.",
            "Call list_connections or list_azure_namespaces to see available connection names and IDs.");
    }

    private async Task<string?> ResolveDefaultSelectorAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_activeConnectionSelector))
        {
            return _activeConnectionSelector;
        }

        // Check running BusLane desktop workspace active tab first.
        var workspace = await _bridge.TryGetWorkspaceAsync(ct);
        var activeTab = workspace?.Tabs.FirstOrDefault(t => t.IsActive && t.IsConnected);
        if (activeTab != null)
        {
            if (activeTab.Mode == ConnectionMode.ConnectionString && !string.IsNullOrWhiteSpace(activeTab.ConnectionId))
            {
                return activeTab.ConnectionId;
            }

            if (activeTab.Mode == ConnectionMode.AzureAccount && !string.IsNullOrWhiteSpace(activeTab.NamespaceId))
            {
                return $"azure:{activeTab.NamespaceId}";
            }
        }

        _preferences.Load();
        if (!string.IsNullOrWhiteSpace(_preferences.McpDefaultConnectionId))
        {
            return _preferences.McpDefaultConnectionId;
        }

        var savedConnections = (await _connectionStorage.GetConnectionsAsync()).ToList();
        if (savedConnections.Count == 1)
        {
            return savedConnections[0].Id;
        }

        return null;
    }

    private static SavedConnection? FindSavedConnection(IReadOnlyList<SavedConnection> connections, string selector)
    {
        return connections.FirstOrDefault(c => string.Equals(c.Id, selector, StringComparison.OrdinalIgnoreCase))
            ?? connections.FirstOrDefault(c => string.Equals(c.Name, selector, StringComparison.OrdinalIgnoreCase))
            ?? connections.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Endpoint) &&
                string.Equals(c.Endpoint, selector, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<ResolvedMcpConnection> ResolveAzureNamespaceAsync(string selector, CancellationToken ct)
    {
        if (!await EnsureAzureSignedInAsync(ct) || _azureAuth.Credential == null)
        {
            throw new McpToolException(
                "AZURE_NOT_AUTHENTICATED",
                "Azure account is not signed in (or cached token expired).",
                "Open BusLane and sign in with your Azure account, then retry.");
        }

        var resolved = await TryResolveAzureNamespaceAsync(selector, ct);
        if (resolved == null)
        {
            throw new McpToolException(
                "AZURE_NAMESPACE_NOT_FOUND",
                $"Azure Service Bus namespace '{selector}' was not found across accessible subscriptions.",
                "Call list_azure_namespaces to list valid namespace IDs and names.");
        }

        return resolved;
    }

    private async Task<ResolvedMcpConnection?> TryResolveAzureNamespaceAsync(string selector, CancellationToken ct)
    {
        if (!_azureAuth.IsAuthenticated || _azureAuth.Credential == null)
        {
            return null;
        }

        var subscriptions = await _azureResources.GetAzureSubscriptionsAsync(ct);
        foreach (var subscription in subscriptions)
        {
            var namespaces = await _azureResources.GetNamespacesAsync(subscription.Id, ct);
            var match = namespaces.FirstOrDefault(ns =>
                string.Equals(ns.Id, selector, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ns.Name, selector, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ns.Endpoint, selector, StringComparison.OrdinalIgnoreCase));

            if (match != null)
            {
                var key = $"azure:{match.Id}";
                var ops = _operationsCache.GetOrAdd(
                    key,
                    _ => _operationsFactory.CreateFromAzureCredential(match.Endpoint, match.Id, _azureAuth.Credential));

                // Azure namespaces carry no tag of their own, so take the strictest tag of saved connections to the same host.
                var environment = (await _connectionStorage.GetConnectionsAsync())
                    .Where(c => string.Equals(c.Endpoint, match.Endpoint, StringComparison.OrdinalIgnoreCase))
                    .Select(c => c.Environment)
                    .DefaultIfEmpty(ConnectionEnvironment.None)
                    .Max();

                return new ResolvedMcpConnection(
                    key,
                    match.Name,
                    match.Endpoint,
                    environment,
                    ConnectionMode.AzureAccount,
                    null,
                    match.Id,
                    null,
                    IsNamespaceLevel: true,
                    ops);
            }
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var kvp in _operationsCache)
        {
            try
            {
                await kvp.Value.DisposeAsync();
            }
            catch
            {
                // Ignore disposal exceptions during shutdown.
            }
        }

        _operationsCache.Clear();
        _authGate.Dispose();
    }
}
