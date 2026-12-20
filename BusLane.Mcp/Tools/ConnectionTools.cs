namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using System.Diagnostics;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.Auth;
using BusLane.Services.ServiceBus;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class ConnectionTools
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly IAzureAuthService _azureAuth;
    private readonly IAzureResourceService _azureResources;
    private readonly IDesktopBridgeClient _bridge;
    private readonly McpToolExecutionContext _exec;

    public ConnectionTools(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        IAzureAuthService azureAuth,
        IAzureResourceService azureResources,
        IDesktopBridgeClient bridge,
        McpToolExecutionContext exec)
    {
        _resolver = resolver;
        _policy = policy;
        _azureAuth = azureAuth;
        _azureResources = azureResources;
        _bridge = bridge;
        _exec = exec;
    }

    [McpServerTool(Name = "list_connections", Title = "List Saved Connections", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists BusLane saved Azure Service Bus connections (without secrets), Azure sign-in status, effective MCP permission mode, and active desktop workspace connection if BusLane is running.")]
    public Task<string> ListConnectionsAsync(CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_connections",
            null,
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);

                var connections = await _resolver.ListSavedConnectionsAsync(ct);
                var azureSignedIn = await _resolver.EnsureAzureSignedInAsync(ct);
                var workspace = await _bridge.TryGetWorkspaceAsync(ct);

                var payload = new
                {
                    ok = true,
                    effectiveMode = _policy.GetEffectiveMode(),
                    productionWritesAllowed = _policy.AreProductionWritesAllowed(),
                    sessionActiveConnection = _resolver.ActiveConnectionSelector,
                    desktopBridgeConnected = workspace != null,
                    desktopActiveTab = workspace?.Tabs.FirstOrDefault(t => t.IsActive),
                    azureAuth = new
                    {
                        isAuthenticated = azureSignedIn,
                        userName = _azureAuth.UserName
                    },
                    connections
                };

                return ((object)payload, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }

    [McpServerTool(Name = "list_azure_namespaces", Title = "List Azure Service Bus Namespaces", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lists Azure subscriptions and Service Bus namespaces accessible via BusLane's cached Azure account login. Pass connection='azure:<namespaceId>' to target one.")]
    public Task<string> ListAzureNamespacesAsync(
        [Description("Optional Azure subscription ID to filter namespaces.")] string? subscriptionId = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_azure_namespaces",
            $"subscriptionId={subscriptionId ?? "*"}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);

                if (!await _resolver.EnsureAzureSignedInAsync(ct))
                {
                    throw new McpToolException(
                        "AZURE_NOT_AUTHENTICATED",
                        "Not signed in to Azure in BusLane (or cached credentials expired).",
                        "Open BusLane and sign in with your Azure account, then retry.");
                }

                var subscriptions = (await _azureResources.GetAzureSubscriptionsAsync(ct)).ToList();
                if (!string.IsNullOrWhiteSpace(subscriptionId))
                {
                    subscriptions = subscriptions
                        .Where(s => string.Equals(s.Id, subscriptionId.Trim(), StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                var results = new List<object>();
                foreach (var sub in subscriptions)
                {
                    var namespaces = (await _azureResources.GetNamespacesAsync(sub.Id, ct))
                        .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(n => new
                        {
                            n.Id,
                            connectionSelector = $"azure:{n.Id}",
                            n.Name,
                            n.Endpoint,
                            n.Location,
                            n.ResourceGroup,
                            n.SubscriptionId
                        })
                        .ToList();

                    results.Add(new
                    {
                        sub.Id,
                        sub.Name,
                        namespaces
                    });
                }

                return ((object)new
                {
                    ok = true,
                    userName = _azureAuth.UserName,
                    subscriptions = results
                }, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }

    [McpServerTool(Name = "set_active_connection", Title = "Set Active Session Connection", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Pins a default Service Bus connection (by saved connection ID, name, endpoint, or 'azure:<namespaceId>') for subsequent calls in this MCP session. Pass null or empty string to clear.")]
    public Task<string> SetActiveConnectionAsync(
        [Description("Connection ID, saved connection name, endpoint, or 'azure:<namespaceId>'. Leave empty to clear.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "set_active_connection",
            $"connection={connection ?? "<clear>"}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);

                if (string.IsNullOrWhiteSpace(connection))
                {
                    _resolver.SetActiveConnection(null);
                    return ((object)new { ok = true, activeConnection = (string?)null }, (string?)null, (ConnectionEnvironment?)null);
                }

                var resolved = await _resolver.ResolveAsync(connection, ct);
                _resolver.SetActiveConnection(connection);

                return ((object)new
                {
                    ok = true,
                    activeConnection = new
                    {
                        resolved.Key,
                        resolved.Name,
                        resolved.Endpoint,
                        resolved.Environment,
                        resolved.Mode,
                        resolved.EntityName,
                        resolved.IsNamespaceLevel
                    }
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "check_connection_health", Title = "Check Connection Health", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Probes connectivity, authentication, and latency against a BusLane Service Bus connection or Azure namespace.")]
    public Task<string> CheckConnectionHealthAsync(
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'. Uses default/active connection if omitted.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "check_connection_health",
            $"connection={connection ?? "<default>"}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);

                var sw = Stopwatch.StartNew();
                var report = await resolved.Operations.CheckConnectionHealthAsync(ct);
                sw.Stop();

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    endpoint = resolved.Endpoint,
                    environment = resolved.Environment,
                    latencyMs = sw.ElapsedMilliseconds,
                    health = report
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }
}
