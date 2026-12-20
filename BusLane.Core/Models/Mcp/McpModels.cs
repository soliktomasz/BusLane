namespace BusLane.Models.Mcp;

using BusLane.Models;

/// <summary>
/// Controls which classes of operations are permitted via the BusLane MCP server.
/// </summary>
public enum McpPermissionMode
{
    /// <summary>
    /// Discovery, inspection, search, analysis, previews, and diagnostics only.
    /// </summary>
    ReadOnly,

    /// <summary>
    /// Read-only operations plus safe writes (send, schedule, replay, resubmit, lock settlement, entity create/update, topology apply).
    /// </summary>
    Standard,

    /// <summary>
    /// Standard operations plus destructive operations (bulk delete, purge, entity/rule deletion).
    /// </summary>
    Full
}

/// <summary>
/// Persisted audit record for every MCP tool invocation.
/// </summary>
public sealed record McpAuditEntry(
    DateTimeOffset Timestamp,
    string ToolName,
    string Outcome,
    long DurationMs,
    McpPermissionMode Mode,
    string? ConnectionName = null,
    ConnectionEnvironment? Environment = null,
    string? ParametersSummary = null,
    string? ErrorCode = null,
    string? Details = null);

/// <summary>
/// Runtime discovery metadata written by the running BusLane desktop app when the loopback bridge is active.
/// Stored with owner-only permissions (0600 / restrictive ACL).
/// </summary>
public sealed record McpRuntimeInfo(
    int Port,
    string Token,
    int ProcessId,
    DateTimeOffset StartedAt,
    string Version);

/// <summary>
/// Summary of an open connection tab in the running BusLane desktop workspace.
/// </summary>
public sealed record McpWorkspaceTabSnapshot(
    string TabId,
    string Title,
    ConnectionMode Mode,
    bool IsActive,
    bool IsConnected,
    string? ConnectionId,
    string? ConnectionName,
    string? Endpoint,
    ConnectionEnvironment Environment,
    string? NamespaceId,
    string? SelectedEntityName,
    string? SelectedTopicName,
    bool ShowDeadLetter,
    string? ScopedSessionId,
    long? SelectedMessageSequenceNumber,
    string? SelectedMessageId);

/// <summary>
/// Live snapshot of the running BusLane desktop workspace.
/// </summary>
public sealed record McpWorkspaceSnapshot(
    bool IsAppLocked,
    bool IsAzureAuthenticated,
    string? AzureUserName,
    string? ActiveTabId,
    IReadOnlyList<McpWorkspaceTabSnapshot> Tabs,
    int CorrelationGroupCount);

/// <summary>
/// Request to focus a specific destination in the running BusLane desktop UI.
/// </summary>
public sealed record McpNavigationRequest(
    string? Connection = null,
    string? EntityName = null,
    string? SubscriptionName = null,
    bool ShowDeadLetter = false,
    long? SequenceNumber = null,
    string? CorrelationId = null);

/// <summary>
/// Result of a desktop UI navigation request.
/// </summary>
public sealed record McpNavigationResult(
    bool Navigated,
    string Message,
    string? ActiveTabId = null,
    string? ResolvedEntity = null);
