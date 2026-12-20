namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.Diagnostics;
using BusLane.Services.Monitoring;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class MonitoringAndDiagnosticsTools
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly IAlertService _alertService;
    private readonly IDiagnosticBundleService _diagnosticBundleService;
    private readonly McpToolExecutionContext _exec;

    public MonitoringAndDiagnosticsTools(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        IAlertService alertService,
        IDiagnosticBundleService diagnosticBundleService,
        McpToolExecutionContext exec)
    {
        _resolver = resolver;
        _policy = policy;
        _alertService = alertService;
        _diagnosticBundleService = diagnosticBundleService;
        _exec = exec;
    }

    [McpServerTool(Name = "evaluate_alerts", Title = "Evaluate Namespace Alerts", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lists BusLane alert rules (with delivery targets redacted), optionally evaluates them live against a namespace's queues/subscriptions, and returns active alerts and recent history.")]
    public Task<string> EvaluateAlertsAsync(
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'. If omitted, returns configured rules and history without live evaluation.")] string? connection = null,
        [Description("Set false to inspect configured rules and history without probing a live namespace.")] bool runLiveEvaluation = true,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "evaluate_alerts",
            $"connection={connection ?? "<none>"},live={runLiveEvaluation}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                _alertService.LoadRules();

                string? connName = null;
                ConnectionEnvironment? env = null;
                IReadOnlyList<AlertEvent> newlyTriggered = [];

                if (runLiveEvaluation)
                {
                    var resolved = await _resolver.ResolveAsync(connection, ct);
                    connName = resolved.Name;
                    env = resolved.Environment;

                    var queues = (await resolved.Operations.GetQueuesAsync(ct)).ToList();
                    var topics = (await resolved.Operations.GetTopicsAsync(ct)).ToList();
                    var subs = new List<SubscriptionInfo>();
                    foreach (var topic in topics)
                    {
                        subs.AddRange(await resolved.Operations.GetSubscriptionsAsync(topic.Name, ct));
                    }

                    newlyTriggered = (await _alertService.EvaluateAlertsAsync(queues, subs, resolved.Endpoint)).ToList();
                }

                var safeRules = _alertService.Rules
                    .Select(r => new
                    {
                        r.Id,
                        r.Name,
                        r.Type,
                        r.Severity,
                        r.Threshold,
                        r.IsEnabled,
                        r.EntityPattern,
                        r.Cooldown,
                        deliveryTargetCount = r.DeliveryTargets?.Count ?? 0
                    })
                    .ToList();

                var safeHistory = _alertService.History
                    .TakeLast(50)
                    .Select(h => new
                    {
                        h.Id,
                        h.RuleId,
                        h.RuleName,
                        h.EntityName,
                        h.EntityType,
                        h.Status,
                        h.Timestamp
                    })
                    .ToList();

                return ((object)new
                {
                    ok = true,
                    connection = connName,
                    rules = safeRules,
                    activeAlerts = _alertService.ActiveAlerts,
                    newlyTriggeredCount = newlyTriggered.Count,
                    recentHistory = safeHistory
                }, connName, env);
            },
            ct);
    }

    [McpServerTool(Name = "manage_alert_rules", Title = "Manage Alert Rules", ReadOnly = false, Idempotent = true, OpenWorld = false)]
    [Description("Creates, updates, enables/disables, removes alert rules, or acknowledges an active alert. Requires 'standard' MCP mode.")]
    public Task<string> ManageAlertRulesAsync(
        [Description("Action: 'create', 'update', 'set_enabled', 'remove', 'acknowledge', or 'clear_acknowledged'.")] string action,
        [Description("Rule ID (required for update, set_enabled, remove; optional for create).")] string? ruleId = null,
        [Description("Rule name (required for create/update).")] string? name = null,
        [Description("Alert type: 'DeadLetterThreshold', 'MessageCountThreshold', or 'QueueSizeThreshold'.")] string? alertType = null,
        [Description("Severity: 'Info', 'Warning', or 'Critical'.")] string? severity = null,
        [Description("Numeric threshold value.")] double? threshold = null,
        [Description("Whether the rule is enabled.")] bool? isEnabled = null,
        [Description("Optional entity name glob/substring pattern.")] string? entityPattern = null,
        [Description("Alert event ID to acknowledge (when action='acknowledge').")] string? alertId = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "manage_alert_rules",
            $"action={action},ruleId={ruleId},alertId={alertId}",
            async () =>
            {
                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    ConnectionEnvironment.None,
                    "manage_alert_rules",
                    ct: ct);

                _alertService.LoadRules();
                var normalized = (action ?? string.Empty).Trim().ToLowerInvariant();

                switch (normalized)
                {
                    case "create":
                    {
                        if (string.IsNullOrWhiteSpace(name) || !threshold.HasValue)
                        {
                            throw new McpToolException("INVALID_ARGUMENT", "name and threshold are required to create an alert rule.");
                        }

                        var parsedType = Enum.TryParse<AlertType>(alertType, true, out var t) ? t : AlertType.DeadLetterThreshold;
                        var parsedSeverity = Enum.TryParse<AlertSeverity>(severity, true, out var s) ? s : AlertSeverity.Warning;
                        var rule = new AlertRule(
                            string.IsNullOrWhiteSpace(ruleId) ? Guid.NewGuid().ToString("N") : ruleId.Trim(),
                            name.Trim(),
                            parsedType,
                            parsedSeverity,
                            threshold.Value,
                            isEnabled ?? true,
                            entityPattern);

                        _alertService.AddRule(rule);
                        return ((object)new { ok = true, action = "created", ruleId = rule.Id, rule.Name }, (string?)null, (ConnectionEnvironment?)null);
                    }
                    case "update":
                    {
                        if (string.IsNullOrWhiteSpace(ruleId))
                        {
                            throw new McpToolException("INVALID_ARGUMENT", "ruleId is required for update.");
                        }

                        var existing = _alertService.Rules.FirstOrDefault(r => string.Equals(r.Id, ruleId.Trim(), StringComparison.OrdinalIgnoreCase))
                            ?? throw new McpToolException("RULE_NOT_FOUND", $"Alert rule '{ruleId}' was not found.");

                        var updated = existing with
                        {
                            Name = string.IsNullOrWhiteSpace(name) ? existing.Name : name.Trim(),
                            Type = Enum.TryParse<AlertType>(alertType, true, out var t) ? t : existing.Type,
                            Severity = Enum.TryParse<AlertSeverity>(severity, true, out var s) ? s : existing.Severity,
                            Threshold = threshold ?? existing.Threshold,
                            IsEnabled = isEnabled ?? existing.IsEnabled,
                            EntityPattern = entityPattern ?? existing.EntityPattern
                        };

                        _alertService.UpdateRule(updated);
                        return ((object)new { ok = true, action = "updated", ruleId = updated.Id, updated.Name }, (string?)null, (ConnectionEnvironment?)null);
                    }
                    case "set_enabled":
                    {
                        if (string.IsNullOrWhiteSpace(ruleId) || !isEnabled.HasValue)
                        {
                            throw new McpToolException("INVALID_ARGUMENT", "ruleId and isEnabled are required for set_enabled.");
                        }

                        _alertService.SetRuleEnabled(ruleId.Trim(), isEnabled.Value);
                        return ((object)new { ok = true, action = "set_enabled", ruleId, isEnabled = isEnabled.Value }, (string?)null, (ConnectionEnvironment?)null);
                    }
                    case "remove":
                    {
                        if (string.IsNullOrWhiteSpace(ruleId))
                        {
                            throw new McpToolException("INVALID_ARGUMENT", "ruleId is required for remove.");
                        }

                        _alertService.RemoveRule(ruleId.Trim());
                        return ((object)new { ok = true, action = "removed", ruleId }, (string?)null, (ConnectionEnvironment?)null);
                    }
                    case "acknowledge":
                    {
                        if (string.IsNullOrWhiteSpace(alertId))
                        {
                            throw new McpToolException("INVALID_ARGUMENT", "alertId is required for acknowledge.");
                        }

                        _alertService.AcknowledgeAlert(alertId.Trim());
                        return ((object)new { ok = true, action = "acknowledged", alertId }, (string?)null, (ConnectionEnvironment?)null);
                    }
                    case "clear_acknowledged":
                    {
                        _alertService.ClearAcknowledgedAlerts();
                        return ((object)new { ok = true, action = "cleared_acknowledged" }, (string?)null, (ConnectionEnvironment?)null);
                    }
                    default:
                        throw new McpToolException("INVALID_ACTION", $"Unsupported action '{action}'. Use create, update, set_enabled, remove, acknowledge, or clear_acknowledged.");
                }
            },
            ct);
    }

    [McpServerTool(Name = "export_diagnostic_bundle", Title = "Export Redacted Diagnostic Bundle", ReadOnly = true, Idempotent = false, OpenWorld = false)]
    [Description("Exports a redacted BusLane diagnostic support zip bundle (secrets and hostnames scrubbed) and returns its file path.")]
    public Task<string> ExportDiagnosticBundleAsync(CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "export_diagnostic_bundle",
            null,
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var bundlePath = await _diagnosticBundleService.ExportAsync(ct);
                return ((object)new
                {
                    ok = true,
                    bundlePath,
                    redacted = true
                }, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }
}
