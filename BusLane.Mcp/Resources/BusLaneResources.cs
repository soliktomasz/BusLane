namespace BusLane.Mcp.Resources;

using System.ComponentModel;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Services.Infrastructure;
using BusLane.Services.Monitoring;
using BusLane.Services.ServiceBus;
using BusLane.Services.Storage;
using BusLane.Services.Templates;
using ModelContextProtocol.Server;

[McpServerResourceType]
public sealed class BusLaneResources
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly INamespaceInboxScoringService _inboxScoring;
    private readonly INamespaceTopologyService _topologyService;
    private readonly ISavedMessageStore _savedMessageStore;
    private readonly IAlertService _alertService;
    private readonly IScheduledMessageManagementService _scheduledManagement;
    private readonly IReplayAuditStore _replayAuditStore;
    private readonly IDesktopBridgeClient _bridge;
    private readonly ISecretRedactor _redactor;

    public BusLaneResources(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        INamespaceInboxScoringService inboxScoring,
        INamespaceTopologyService topologyService,
        ISavedMessageStore savedMessageStore,
        IAlertService alertService,
        IScheduledMessageManagementService scheduledManagement,
        IReplayAuditStore replayAuditStore,
        IDesktopBridgeClient bridge,
        ISecretRedactor redactor)
    {
        _resolver = resolver;
        _policy = policy;
        _inboxScoring = inboxScoring;
        _topologyService = topologyService;
        _savedMessageStore = savedMessageStore;
        _alertService = alertService;
        _scheduledManagement = scheduledManagement;
        _replayAuditStore = replayAuditStore;
        _bridge = bridge;
        _redactor = redactor;
    }

    [McpServerResource(UriTemplate = "buslane://connections", Name = "Saved Connections", MimeType = "application/json")]
    [Description("Sanitized list of BusLane saved Azure Service Bus connections (without secrets) and MCP mode.")]
    public async Task<string> GetConnectionsAsync(CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var connections = await _resolver.ListSavedConnectionsAsync(ct);
        return McpToolExecutionContext.SerializeJson(new
        {
            effectiveMode = _policy.GetEffectiveMode(),
            productionWritesAllowed = _policy.AreProductionWritesAllowed(),
            connections
        }, _redactor);
    }

    [McpServerResource(UriTemplate = "buslane://connections/{connection}/overview", Name = "Namespace Overview", MimeType = "application/json")]
    [Description("Priority-ranked operational overview of queues, topics, subscriptions, and dead-letter backlogs for a connection.")]
    public async Task<string> GetConnectionOverviewAsync(string connection, CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var resolved = await _resolver.ResolveAsync(connection, ct);
        var queues = (await resolved.Operations.GetQueuesAsync(ct)).ToList();
        var topics = (await resolved.Operations.GetTopicsAsync(ct)).ToList();
        var subs = new List<SubscriptionInfo>();
        foreach (var topic in topics)
        {
            subs.AddRange(await resolved.Operations.GetSubscriptionsAsync(topic.Name, ct));
        }

        var ranked = _inboxScoring.Rank(queues, subs, _alertService.ActiveAlerts).Take(25).ToList();
        return McpToolExecutionContext.SerializeJson(new
        {
            connection = resolved.Name,
            resolved.Endpoint,
            resolved.Environment,
            queueCount = queues.Count,
            topicCount = topics.Count,
            subscriptionCount = subs.Count,
            totalActive = queues.Sum(q => q.ActiveMessageCount) + subs.Sum(s => s.ActiveMessageCount),
            totalDeadLetter = queues.Sum(q => q.DeadLetterCount) + subs.Sum(s => s.DeadLetterCount),
            priorityEntities = ranked
        }, _redactor);
    }

    [McpServerResource(UriTemplate = "buslane://connections/{connection}/topology", Name = "Namespace Topology", MimeType = "application/json")]
    [Description("Portable BusLane namespace topology JSON (queues, topics, subscriptions, and rules).")]
    public async Task<string> GetConnectionTopologyAsync(string connection, CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var resolved = await _resolver.ResolveAsync(connection, ct);
        var doc = await _topologyService.ExportAsync(resolved.Operations, ct);
        var json = NamespaceTopologySerializer.Serialize(doc);
        return _redactor.RedactSecrets(json) ?? json;
    }

    [McpServerResource(UriTemplate = "buslane://connections/{connection}/queues/{queue}", Name = "Queue Details", MimeType = "application/json")]
    [Description("Detailed runtime counters and configuration properties for a Service Bus queue.")]
    public async Task<string> GetQueueDetailsAsync(string connection, string queue, CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var resolved = await _resolver.ResolveAsync(connection, ct);
        var info = await resolved.Operations.GetQueueInfoAsync(queue, ct);
        return McpToolExecutionContext.SerializeJson(new { connection = resolved.Name, queue = info }, _redactor);
    }

    [McpServerResource(UriTemplate = "buslane://connections/{connection}/topics/{topic}/subscriptions/{subscription}", Name = "Subscription Details", MimeType = "application/json")]
    [Description("Detailed counters, properties, and filter rules for a Service Bus topic subscription.")]
    public async Task<string> GetSubscriptionDetailsAsync(string connection, string topic, string subscription, CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var resolved = await _resolver.ResolveAsync(connection, ct);
        var subs = await resolved.Operations.GetSubscriptionsAsync(topic, ct);
        var info = subs.FirstOrDefault(s => string.Equals(s.Name, subscription, StringComparison.OrdinalIgnoreCase));
        var rules = info != null
            ? await resolved.Operations.GetSubscriptionRulesAsync(topic, info.Name, ct)
            : [];
        return McpToolExecutionContext.SerializeJson(new { connection = resolved.Name, subscription = info, rules }, _redactor);
    }

    [McpServerResource(UriTemplate = "buslane://templates", Name = "Saved Message Templates", MimeType = "application/json")]
    [Description("BusLane saved message templates and their extracted {{token}} names.")]
    public async Task<string> GetTemplatesAsync(CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var templates = await _savedMessageStore.LoadAsync(ct);
        return McpToolExecutionContext.SerializeJson(templates.Select(t => new
        {
            t.Id,
            t.Name,
            t.Category,
            t.Tags,
            t.ContentType,
            t.Subject,
            tokens = MessageTemplateEngine.ExtractTokenNames(t),
            t.Body,
            t.CustomProperties
        }).ToList(), _redactor);
    }

    [McpServerResource(UriTemplate = "buslane://alerts/rules", Name = "Alert Rules", MimeType = "application/json")]
    [Description("Configured BusLane alert rules with webhook delivery targets redacted.")]
    public async Task<string> GetAlertRulesAsync(CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        _alertService.LoadRules();
        var safeRules = _alertService.Rules.Select(r => new
        {
            r.Id,
            r.Name,
            r.Type,
            r.Severity,
            r.Threshold,
            r.IsEnabled,
            r.EntityPattern,
            r.Cooldown
        }).ToList();
        return McpToolExecutionContext.SerializeJson(safeRules, _redactor);
    }

    [McpServerResource(UriTemplate = "buslane://scheduled", Name = "Scheduled Messages Index", MimeType = "application/json")]
    [Description("BusLane local index of scheduled messages and their resolved statuses.")]
    public async Task<string> GetScheduledMessagesAsync(CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var entries = await _scheduledManagement.RefreshAsync(ct);
        return McpToolExecutionContext.SerializeJson(entries.Select(e => new
        {
            e.Entry.RecordId,
            e.Entry.ConnectionName,
            e.Entry.Environment,
            e.Entry.EntityName,
            e.Entry.SequenceNumber,
            e.Entry.ScheduledEnqueueTime,
            e.Entry.Status,
            e.LocalState,
            e.IsStale
        }).ToList(), _redactor);
    }

    [McpServerResource(UriTemplate = "buslane://audit/replays", Name = "Replay Audit History", MimeType = "application/json")]
    [Description("Recent BusLane message replay audit history.")]
    public async Task<string> GetReplayAuditAsync(CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var entries = (await _replayAuditStore.LoadAsync(ct))
            .OrderByDescending(e => e.Timestamp)
            .Take(50)
            .ToList();
        return McpToolExecutionContext.SerializeJson(entries, _redactor);
    }

    [McpServerResource(UriTemplate = "buslane://workspace/active", Name = "Active Desktop Workspace", MimeType = "application/json")]
    [Description("Live state of the running BusLane desktop workspace when the desktop bridge is enabled.")]
    public async Task<string> GetActiveWorkspaceAsync(CancellationToken ct = default)
    {
        await _policy.EnsureAccessAllowedAsync(ct);
        var snapshot = await _bridge.TryGetWorkspaceAsync(ct);
        return McpToolExecutionContext.SerializeJson(new
        {
            connected = snapshot != null,
            workspace = snapshot
        }, _redactor);
    }
}
