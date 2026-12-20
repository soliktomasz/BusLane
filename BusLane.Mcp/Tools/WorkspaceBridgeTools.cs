namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class WorkspaceBridgeTools
{
    private readonly IDesktopBridgeClient _bridge;
    private readonly IMcpPolicyGuard _policy;
    private readonly McpToolExecutionContext _exec;

    public WorkspaceBridgeTools(
        IDesktopBridgeClient bridge,
        IMcpPolicyGuard policy,
        McpToolExecutionContext exec)
    {
        _bridge = bridge;
        _policy = policy;
        _exec = exec;
    }

    [McpServerTool(Name = "get_workspace_context", Title = "Get Running BusLane Workspace Context", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the live UI workspace state of a running BusLane desktop instance (open tabs, active connection/entity, dead-letter toggle, selected message) when the desktop bridge is enabled.")]
    public Task<string> GetWorkspaceContextAsync(CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "get_workspace_context",
            null,
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var snapshot = await _bridge.TryGetWorkspaceAsync(ct);
                if (snapshot == null)
                {
                    return ((object)new
                    {
                        ok = true,
                        connected = false,
                        message = "BusLane desktop bridge is not active. Open BusLane and enable 'Live Desktop Bridge' in Settings -> MCP Server to share live tabs and UI context."
                    }, (string?)null, (ConnectionEnvironment?)null);
                }

                return ((object)new
                {
                    ok = true,
                    connected = true,
                    workspace = snapshot
                }, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }

    [McpServerTool(Name = "get_correlation_catalog", Title = "Get Live Correlation Catalog", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Reads in-memory correlation groups collected across loaded and live-streamed messages in the running BusLane desktop session.")]
    public Task<string> GetCorrelationCatalogAsync(
        [Description("Optional substring filter on correlationId/sessionId.")] string? filter = null,
        [Description("Maximum correlation groups to return (1-50, default 20).")] int maxGroups = 20,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "get_correlation_catalog",
            $"filter={filter},maxGroups={maxGroups}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var groups = await _bridge.TryGetCorrelationGroupsAsync(ct);
                if (groups == null)
                {
                    return ((object)new
                    {
                        ok = true,
                        connected = false,
                        message = "BusLane desktop bridge is not active. Use trace_correlation to scan broker entities directly."
                    }, (string?)null, (ConnectionEnvironment?)null);
                }

                var clampedMax = Math.Clamp(maxGroups, 1, 50);
                var filtered = groups
                    .Where(g => string.IsNullOrWhiteSpace(filter) ||
                        g.DisplayId.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase))
                    .Take(clampedMax)
                    .Select(g => new
                    {
                        g.Key,
                        g.DisplayId,
                        g.UsesSessionFallback,
                        messageCount = g.Messages.Count,
                        messages = g.Messages.Select(m => new
                        {
                            m.Source,
                            m.NamespaceName,
                            m.Environment,
                            m.EntityName,
                            m.SubscriptionName,
                            m.MessageId,
                            m.SequenceNumber,
                            m.EnqueuedTime,
                            m.Subject,
                            bodyPreview = m.Body.Length > 300 ? m.Body[..300] + "…" : m.Body
                        }).ToList()
                    })
                    .ToList();

                return ((object)new
                {
                    ok = true,
                    connected = true,
                    totalGroupCount = groups.Count,
                    returnedGroupCount = filtered.Count,
                    groups = filtered
                }, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }

    [McpServerTool(Name = "open_in_buslane", Title = "Open Entity or Message in BusLane UI", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Brings the running BusLane desktop window to focus and navigates to a specific connection, entity, dead-letter subqueue, message sequence number, or Correlation Explorer group.")]
    public Task<string> OpenInBusLaneAsync(
        [Description("Optional connection name or ID to focus.")] string? connection = null,
        [Description("Optional queue or topic name to select.")] string? entityName = null,
        [Description("Optional subscription name to select.")] string? subscriptionName = null,
        [Description("Whether to toggle Dead-Letter view.")] bool showDeadLetter = false,
        [Description("Optional message sequence number to highlight.")] long? sequenceNumber = null,
        [Description("Optional correlationId to open in Correlation Explorer.")] string? correlationId = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "open_in_buslane",
            $"connection={connection},entity={entityName},sub={subscriptionName},dlq={showDeadLetter},seq={sequenceNumber},corr={correlationId}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);

                var result = await _bridge.TryNavigateAsync(
                    new McpNavigationRequest(connection, entityName, subscriptionName, showDeadLetter, sequenceNumber, correlationId),
                    ct);

                if (result == null)
                {
                    throw new McpToolException(
                        "DESKTOP_BRIDGE_UNAVAILABLE",
                        "BusLane desktop app is not running or Live Desktop Bridge is disabled.",
                        "Open BusLane and enable 'Live Desktop Bridge' in Settings -> MCP Server.");
                }

                return ((object)new
                {
                    ok = result.Navigated,
                    result.Message,
                    result.ActiveTabId,
                    result.ResolvedEntity
                }, connection, (ConnectionEnvironment?)null);
            },
            ct);
    }
}
