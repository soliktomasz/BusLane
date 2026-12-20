namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.ServiceBus;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class TopologyAndAdminTools
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly IMcpConfirmationTokenService _confirmationTokens;
    private readonly IMcpEntityMetadataCache _metadataCache;
    private readonly INamespaceTopologyService _topologyService;
    private readonly McpToolExecutionContext _exec;

    public TopologyAndAdminTools(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        IMcpConfirmationTokenService confirmationTokens,
        IMcpEntityMetadataCache metadataCache,
        INamespaceTopologyService topologyService,
        McpToolExecutionContext exec)
    {
        _resolver = resolver;
        _policy = policy;
        _confirmationTokens = confirmationTokens;
        _metadataCache = metadataCache;
        _topologyService = topologyService;
        _exec = exec;
    }

    [McpServerTool(Name = "export_namespace_topology", Title = "Export Namespace Topology JSON", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Exports queues, topics, subscriptions, and rules from a Service Bus namespace as a portable BusLane topology JSON document.")]
    public Task<string> ExportNamespaceTopologyAsync(
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "export_namespace_topology",
            $"connection={connection ?? "<default>"}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var document = await _topologyService.ExportAsync(resolved.Operations, ct);

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    environment = resolved.Environment,
                    queueCount = document.Queues.Count,
                    topicCount = document.Topics.Count,
                    topologyJson = NamespaceTopologySerializer.Serialize(document)
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "plan_topology_import", Title = "Plan Non-Destructive Topology Import / Diff", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Compares a topology JSON document (or directly exports from sourceConnection!) against targetConnection and returns a non-destructive create/update/skip plan plus a confirmationToken for apply_topology_import.")]
    public Task<string> PlanTopologyImportAsync(
        [Description("Topology JSON document from export_namespace_topology. Optional when sourceConnection is provided.")] string? topologyJson = null,
        [Description("Optional source connection name/ID to export live topology from for direct environment-to-environment diffing.")] string? sourceConnection = null,
        [Description("Optional target connection name/ID (defaults to active connection).")] string? targetConnection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "plan_topology_import",
            $"source={sourceConnection ?? "<json>"},target={targetConnection ?? "<default>"}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var target = await _resolver.ResolveAsync(targetConnection, ct);
                var (document, canonicalJson) = await ResolveTopologyDocumentAsync(topologyJson, sourceConnection, ct);

                var plan = await _topologyService.BuildImportPlanAsync(target.Operations, document, ct);
                var fingerprint = McpConfirmationTokenService.BuildFingerprint(target.Key, canonicalJson);
                var token = _confirmationTokens.Issue("apply_topology_import", fingerprint);

                var createCount = plan.Actions.Count(a => a.ActionType is TopologyImportActionType.CreateQueue or TopologyImportActionType.CreateTopic or TopologyImportActionType.CreateSubscription or TopologyImportActionType.CreateRule);
                var updateCount = plan.Actions.Count(a => a.ActionType is TopologyImportActionType.UpdateQueue or TopologyImportActionType.UpdateTopic or TopologyImportActionType.UpdateSubscription);
                var skipCount = plan.Actions.Count(a => a.ActionType == TopologyImportActionType.Skip);

                return ((object)new
                {
                    ok = true,
                    targetConnection = target.Name,
                    targetEnvironment = target.Environment,
                    hasChanges = plan.HasChanges,
                    createCount,
                    updateCount,
                    skipCount,
                    confirmationToken = token.Token,
                    confirmationExpiresAt = token.ExpiresAt,
                    actions = plan.Actions
                }, target.Name, (ConnectionEnvironment?)target.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "apply_topology_import", Title = "Apply Non-Destructive Topology Import", ReadOnly = false, Idempotent = true, OpenWorld = true)]
    [Description("Applies create and update actions from a planned topology import against targetConnection. Always requires confirmationToken from plan_topology_import and 'standard' MCP mode.")]
    public Task<string> ApplyTopologyImportAsync(
        [Description("Confirmation token obtained from plan_topology_import.")] string confirmationToken,
        [Description("Topology JSON document (must match plan). Optional when sourceConnection was used.")] string? topologyJson = null,
        [Description("Optional source connection name/ID (must match plan).")] string? sourceConnection = null,
        [Description("Optional target connection name/ID.")] string? targetConnection = null,
        [Description("Explicitly acknowledge applying topology changes to a Production connection.")] bool acknowledgeProduction = false,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "apply_topology_import",
            $"source={sourceConnection ?? "<json>"},target={targetConnection ?? "<default>"}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var target = await _resolver.ResolveAsync(targetConnection, ct);
                var (document, canonicalJson) = await ResolveTopologyDocumentAsync(topologyJson, sourceConnection, ct);

                var fingerprint = McpConfirmationTokenService.BuildFingerprint(target.Key, canonicalJson);
                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    target.Environment,
                    "apply_topology_import",
                    requiresConfirmation: true,
                    confirmationToken: confirmationToken,
                    confirmationFingerprint: fingerprint,
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                var plan = await _topologyService.BuildImportPlanAsync(target.Operations, document, ct);
                await _topologyService.ApplyImportPlanAsync(target.Operations, document, plan, ct);
                _metadataCache.Invalidate(target.Key);

                var createdCount = plan.Actions.Count(a => a.ActionType is TopologyImportActionType.CreateQueue or TopologyImportActionType.CreateTopic or TopologyImportActionType.CreateSubscription or TopologyImportActionType.CreateRule);
                var updatedCount = plan.Actions.Count(a => a.ActionType is TopologyImportActionType.UpdateQueue or TopologyImportActionType.UpdateTopic or TopologyImportActionType.UpdateSubscription);
                var skippedCount = plan.Actions.Count(a => a.ActionType == TopologyImportActionType.Skip);

                return ((object)new
                {
                    ok = true,
                    applied = true,
                    targetConnection = target.Name,
                    createdCount,
                    updatedCount,
                    skippedCount
                }, target.Name, (ConnectionEnvironment?)target.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "manage_entity", Title = "Create, Update, or Delete Entity/Rule", ReadOnly = false, Destructive = true, OpenWorld = true)]
    [Description("Creates, updates, or deletes a queue, topic, subscription, or subscription rule. Create/update require 'standard' mode; delete requires 'full' mode and a two-step dryRun=true confirmationToken.")]
    public Task<string> ManageEntityAsync(
        [Description("Action: 'create', 'update', or 'delete'.")] string action,
        [Description("Entity kind: 'queue', 'topic', 'subscription', or 'rule'.")] string entityKind,
        [Description("Queue or topic name.")] string entityName,
        [Description("Subscription name (required for kind='subscription' or 'rule').")] string? subscriptionName = null,
        [Description("Rule name (required for kind='rule').")] string? ruleName = null,
        [Description("Enable sessions when creating a queue or subscription.")] bool requiresSession = false,
        [Description("Default message TTL in seconds.")] int? defaultTtlSeconds = null,
        [Description("Lock duration in seconds (queues/subscriptions).")] int? lockDurationSeconds = null,
        [Description("Max delivery count (queues/subscriptions).")] int? maxDeliveryCount = null,
        [Description("Enable dead-lettering on message expiration.")] bool? deadLetterOnExpiration = null,
        [Description("Enable batched operations.")] bool? enableBatchedOperations = null,
        [Description("SQL filter expression (for rule creation).")] string? sqlFilterExpression = null,
        [Description("Optional SQL action expression (for rule creation).")] string? sqlActionExpression = null,
        [Description("Set true to preview and generate a confirmationToken (mandatory before delete or Production mutation).")] bool dryRun = false,
        [Description("Confirmation token from dryRun=true.")] string? confirmationToken = null,
        [Description("Explicitly acknowledge mutating a Production namespace.")] bool acknowledgeProduction = false,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "manage_entity",
            $"action={action},kind={entityKind},entity={entityName},sub={subscriptionName},rule={ruleName},dryRun={dryRun}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var act = (action ?? string.Empty).Trim().ToLowerInvariant();
                var kind = (entityKind ?? string.Empty).Trim().ToLowerInvariant();

                if (act is not ("create" or "update" or "delete"))
                {
                    throw new McpToolException("INVALID_ACTION", "action must be 'create', 'update', or 'delete'.");
                }

                if (kind is not ("queue" or "topic" or "subscription" or "rule"))
                {
                    throw new McpToolException("INVALID_KIND", "entityKind must be 'queue', 'topic', 'subscription', or 'rule'.");
                }

                var fingerprint = McpConfirmationTokenService.BuildFingerprint(
                    resolved.Key, act, kind, entityName, subscriptionName, ruleName,
                    requiresSession.ToString(), defaultTtlSeconds?.ToString(), lockDurationSeconds?.ToString(),
                    maxDeliveryCount?.ToString(), deadLetterOnExpiration?.ToString(), enableBatchedOperations?.ToString(),
                    sqlFilterExpression, sqlActionExpression);

                if (dryRun)
                {
                    var token = _confirmationTokens.Issue("manage_entity", fingerprint);
                    return ((object)new
                    {
                        ok = true,
                        dryRun = true,
                        action = act,
                        entityKind = kind,
                        connection = resolved.Name,
                        environment = resolved.Environment,
                        entityName,
                        subscriptionName,
                        ruleName,
                        requiredMode = act == "delete" ? McpPermissionMode.Full : McpPermissionMode.Standard,
                        confirmationToken = token.Token,
                        confirmationExpiresAt = token.ExpiresAt
                    }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                }

                var requiredMode = act == "delete" ? McpPermissionMode.Full : McpPermissionMode.Standard;
                var requiresConfirm = act == "delete" || resolved.Environment == ConnectionEnvironment.Production;

                await _policy.EnsureOperationAllowedAsync(
                    requiredMode,
                    resolved.Environment,
                    "manage_entity",
                    requiresConfirmation: requiresConfirm,
                    confirmationToken: confirmationToken,
                    confirmationFingerprint: fingerprint,
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                TimeSpan? ttl = defaultTtlSeconds.HasValue ? TimeSpan.FromSeconds(Math.Max(1, defaultTtlSeconds.Value)) : null;
                TimeSpan? lockDur = lockDurationSeconds.HasValue ? TimeSpan.FromSeconds(Math.Max(5, lockDurationSeconds.Value)) : null;

                switch ((kind, act))
                {
                    case ("queue", "create"):
                        await resolved.Operations.CreateQueueAsync(new QueueCreationOptions(
                            entityName, requiresSession, ttl, lockDur, null, null, null,
                            enableBatchedOperations, maxDeliveryCount, deadLetterOnExpiration), ct);
                        break;
                    case ("queue", "update"):
                        await resolved.Operations.UpdateQueueAsync(entityName, new QueueUpdateOptions(
                            lockDur, ttl, deadLetterOnExpiration, enableBatchedOperations, maxDeliveryCount), ct);
                        break;
                    case ("queue", "delete"):
                        await resolved.Operations.DeleteQueueAsync(entityName, ct);
                        break;
                    case ("topic", "create"):
                        await resolved.Operations.CreateTopicAsync(new TopicCreationOptions(
                            entityName, ttl, null, null, null, enableBatchedOperations), ct);
                        break;
                    case ("topic", "update"):
                        await resolved.Operations.UpdateTopicAsync(entityName, new TopicUpdateOptions(
                            ttl, enableBatchedOperations), ct);
                        break;
                    case ("topic", "delete"):
                        await resolved.Operations.DeleteTopicAsync(entityName, ct);
                        break;
                    case ("subscription", "create"):
                        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionName);
                        await resolved.Operations.CreateSubscriptionAsync(entityName, new SubscriptionCreationOptions(subscriptionName, requiresSession), ct);
                        break;
                    case ("subscription", "update"):
                        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionName);
                        await resolved.Operations.UpdateSubscriptionAsync(entityName, subscriptionName, new SubscriptionUpdateOptions(
                            lockDur, maxDeliveryCount, ttl, null, null, null, enableBatchedOperations, deadLetterOnExpiration), ct);
                        break;
                    case ("subscription", "delete"):
                        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionName);
                        await resolved.Operations.DeleteSubscriptionAsync(entityName, subscriptionName, ct);
                        break;
                    case ("rule", "create"):
                        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionName);
                        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
                        var filterType = string.IsNullOrWhiteSpace(sqlFilterExpression)
                            ? SubscriptionRuleFilterType.True
                            : SubscriptionRuleFilterType.Sql;
                        await resolved.Operations.CreateSubscriptionRuleAsync(
                            entityName,
                            subscriptionName,
                            new SubscriptionRuleCreationOptions(ruleName, sqlFilterExpression, filterType, sqlActionExpression),
                            ct);
                        break;
                    case ("rule", "delete"):
                        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionName);
                        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
                        await resolved.Operations.DeleteSubscriptionRuleAsync(entityName, subscriptionName, ruleName, ct);
                        break;
                    default:
                        throw new McpToolException("UNSUPPORTED_OPERATION", $"Action '{act}' is not supported for entity kind '{kind}'.");
                }

                _metadataCache.Invalidate(resolved.Key);

                return ((object)new
                {
                    ok = true,
                    action = act,
                    entityKind = kind,
                    connection = resolved.Name,
                    entityName,
                    subscriptionName,
                    ruleName
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "purge_or_delete_messages", Title = "Purge or Bulk-Delete Messages (2-Step)", ReadOnly = false, Destructive = true, OpenWorld = true)]
    [Description("Strictly two-step destructive tool to purge an entire queue/subscription/DLQ or delete specific sequence numbers. ALWAYS call with preview=true first to inspect counts and obtain a confirmationToken; execution requires 'full' MCP mode.")]
    public Task<string> PurgeOrDeleteMessagesAsync(
        [Description("Operation: 'purge' (all messages in scope) or 'delete' (specific sequenceNumbers).")] string operation,
        [Description("Queue or topic name.")] string entityName,
        [Description("Optional subscription name for a topic.")] string? subscriptionName = null,
        [Description("Set true to target the dead-letter subqueue.")] bool deadLetter = false,
        [Description("Specific sequence numbers to delete (required when operation='delete').")] long[]? sequenceNumbers = null,
        [Description("Set true to preview impacted count and issue a confirmationToken (default true).")] bool preview = true,
        [Description("Confirmation token returned by preview=true (required when preview=false).")] string? confirmationToken = null,
        [Description("Explicitly acknowledge destructive deletion on a Production connection.")] bool acknowledgeProduction = false,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "purge_or_delete_messages",
            $"op={operation},entity={entityName},sub={subscriptionName},dlq={deadLetter},preview={preview}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var op = (operation ?? string.Empty).Trim().ToLowerInvariant();
                if (op is not ("purge" or "delete"))
                {
                    throw new McpToolException("INVALID_OPERATION", "operation must be 'purge' or 'delete'.");
                }

                var distinctSeqs = sequenceNumbers?.Distinct().OrderBy(static s => s).ToList() ?? [];
                if (op == "delete" && distinctSeqs.Count == 0)
                {
                    throw new McpToolException("INVALID_ARGUMENT", "sequenceNumbers is required when operation='delete'.");
                }

                var requiresSession = await _metadataCache.ResolveRequiresSessionAsync(
                    resolved.Key, resolved.Operations, entityName, subscriptionName, null, ct);

                var fingerprint = McpConfirmationTokenService.BuildFingerprint(
                    resolved.Key, op, entityName, subscriptionName, deadLetter.ToString(), string.Join(",", distinctSeqs));

                if (preview)
                {
                    if (op == "purge")
                    {
                        var purgePreview = await resolved.Operations.PreviewPurgeMessagesAsync(entityName, subscriptionName, deadLetter, ct);
                        var token = _confirmationTokens.Issue("purge_or_delete_messages", fingerprint);
                        return ((object)new
                        {
                            ok = true,
                            preview = true,
                            operation = "purge",
                            connection = resolved.Name,
                            environment = resolved.Environment,
                            confirmationToken = token.Token,
                            confirmationExpiresAt = token.ExpiresAt,
                            details = purgePreview
                        }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                    }
                    else
                    {
                        var token = _confirmationTokens.Issue("purge_or_delete_messages", fingerprint);
                        return ((object)new
                        {
                            ok = true,
                            preview = true,
                            operation = "delete",
                            connection = resolved.Name,
                            environment = resolved.Environment,
                            entityName,
                            subscriptionName,
                            deadLetter,
                            requestedCount = distinctSeqs.Count,
                            sequenceNumbers = distinctSeqs,
                            confirmationToken = token.Token,
                            confirmationExpiresAt = token.ExpiresAt
                        }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                    }
                }

                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Full,
                    resolved.Environment,
                    "purge_or_delete_messages",
                    requiresConfirmation: true,
                    confirmationToken: confirmationToken,
                    confirmationFingerprint: fingerprint,
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                BulkOperationExecutionResult result;
                if (op == "purge")
                {
                    result = await resolved.Operations.PurgeMessagesDetailedAsync(
                        entityName, subscriptionName, deadLetter, progress: null, requiresSession, ct);
                }
                else
                {
                    var identifiers = distinctSeqs.Select(seq => new MessageIdentifier(seq, null));
                    result = await resolved.Operations.DeleteMessagesDetailedAsync(
                        entityName, subscriptionName, identifiers, deadLetter, progress: null, requiresSession, ct);
                }

                return ((object)new
                {
                    ok = result.Status == BulkOperationCompletionStatus.Succeeded,
                    operation = op,
                    connection = resolved.Name,
                    status = result.Status,
                    summary = result.FinalSummary,
                    result.RequestedCount,
                    result.SucceededCount,
                    result.FailedCount,
                    result.RetryableFailureCount,
                    result.NonRetryableFailureCount,
                    failures = result.ClassifiedFailures
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    private async Task<(NamespaceTopologyDocument Document, string CanonicalJson)> ResolveTopologyDocumentAsync(
        string? topologyJson,
        string? sourceConnection,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(sourceConnection))
        {
            var source = await _resolver.ResolveAsync(sourceConnection, ct);
            var exported = await _topologyService.ExportAsync(source.Operations, ct);
            return (exported, NamespaceTopologySerializer.Serialize(exported));
        }

        if (string.IsNullOrWhiteSpace(topologyJson))
        {
            throw new McpToolException(
                "INVALID_ARGUMENT",
                "Provide either topologyJson or sourceConnection.");
        }

        var doc = NamespaceTopologySerializer.Deserialize(topologyJson);
        return (doc, NamespaceTopologySerializer.Serialize(doc));
    }
}
