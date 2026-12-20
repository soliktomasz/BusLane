namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Services.Monitoring;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class EntityDiscoveryTools
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly INamespaceInboxScoringService _inboxScoring;
    private readonly IAlertService _alertService;
    private readonly McpToolExecutionContext _exec;

    public EntityDiscoveryTools(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        INamespaceInboxScoringService inboxScoring,
        IAlertService alertService,
        McpToolExecutionContext exec)
    {
        _resolver = resolver;
        _policy = policy;
        _inboxScoring = inboxScoring;
        _alertService = alertService;
        _exec = exec;
    }

    [McpServerTool(Name = "get_namespace_overview", Title = "Get Namespace Health Overview", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("High-signal operational overview of a Service Bus namespace: entity totals, active/dead-letter/scheduled backlogs, priority-ranked problem entities, and triggered alerts. Ideal starting point for triage.")]
    public Task<string> GetNamespaceOverviewAsync(
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        [Description("Maximum number of priority-ranked entities to include (1-50, default 15).")] int topIssues = 15,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "get_namespace_overview",
            $"connection={connection ?? "<default>"},topIssues={topIssues}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var clampedTop = Math.Clamp(topIssues, 1, 50);

                var queues = (await resolved.Operations.GetQueuesAsync(ct)).ToList();
                var topics = (await resolved.Operations.GetTopicsAsync(ct)).ToList();
                var subscriptions = new List<SubscriptionInfo>();

                foreach (var topic in topics)
                {
                    var subs = await resolved.Operations.GetSubscriptionsAsync(topic.Name, ct);
                    subscriptions.AddRange(subs);
                }

                var triggeredAlerts = (await _alertService.EvaluateAlertsAsync(queues, subscriptions, resolved.Endpoint)).ToList();
                var ranked = _inboxScoring.Rank(queues, subscriptions, _alertService.ActiveAlerts);

                var priorityItems = ranked
                    .Where(item => item.Score > 0 || item.DeadLetterCount > 0 || item.ActiveAlertCount > 0)
                    .Take(clampedTop)
                    .ToList();

                var payload = new
                {
                    ok = true,
                    connection = new
                    {
                        resolved.Name,
                        resolved.Endpoint,
                        resolved.Environment,
                        resolved.Mode
                    },
                    summary = new
                    {
                        queueCount = queues.Count,
                        topicCount = topics.Count,
                        subscriptionCount = subscriptions.Count,
                        totalActiveMessages = queues.Sum(q => q.ActiveMessageCount) + subscriptions.Sum(s => s.ActiveMessageCount),
                        totalDeadLetterMessages = queues.Sum(q => q.DeadLetterCount) + subscriptions.Sum(s => s.DeadLetterCount),
                        totalScheduledMessages = queues.Sum(q => q.ScheduledCount),
                        entitiesWithDeadLetters = queues.Count(q => q.DeadLetterCount > 0) + subscriptions.Count(s => s.DeadLetterCount > 0),
                        activeAlertCount = _alertService.ActiveAlerts.Count,
                        newlyTriggeredAlertCount = triggeredAlerts.Count
                    },
                    topPriorityEntities = priorityItems,
                    activeAlerts = _alertService.ActiveAlerts
                        .Select(a => new
                        {
                            a.Id,
                            ruleName = a.Rule.Name,
                            a.Rule.Severity,
                            a.Rule.Type,
                            a.EntityName,
                            a.EntityType,
                            a.CurrentValue,
                            a.Rule.Threshold,
                            a.TriggeredAt,
                            a.IsAcknowledged
                        })
                        .ToList()
                };

                return ((object)payload, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "list_entities", Title = "List Queues, Topics & Subscriptions", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lists queues, topics, and/or topic subscriptions with live message counts and optional filters.")]
    public Task<string> ListEntitiesAsync(
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        [Description("Entity kind filter: 'all', 'queues', 'topics', or 'subscriptions' (default 'all').")] string kind = "all",
        [Description("Optional case-insensitive substring filter on entity name.")] string? nameContains = null,
        [Description("Optional topic name when listing subscriptions for a single topic.")] string? topicName = null,
        [Description("When true, returns only entities with DeadLetterCount > 0.")] bool onlyWithDeadLetters = false,
        [Description("When true, returns only entities with ActiveMessageCount > 0.")] bool onlyWithActiveMessages = false,
        [Description("Optional filter for session-enabled entities.")] bool? requiresSession = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_entities",
            $"connection={connection ?? "<default>"},kind={kind},nameContains={nameContains},dlqOnly={onlyWithDeadLetters}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var normalizedKind = (kind ?? "all").Trim().ToLowerInvariant();

                bool MatchesName(string name) =>
                    string.IsNullOrWhiteSpace(nameContains) ||
                    name.Contains(nameContains.Trim(), StringComparison.OrdinalIgnoreCase);

                IReadOnlyList<object>? queuesResult = null;
                if (normalizedKind is "all" or "queues")
                {
                    var queues = await resolved.Operations.GetQueuesAsync(ct);
                    queuesResult = queues
                        .Where(q => MatchesName(q.Name))
                        .Where(q => !onlyWithDeadLetters || q.DeadLetterCount > 0)
                        .Where(q => !onlyWithActiveMessages || q.ActiveMessageCount > 0)
                        .Where(q => !requiresSession.HasValue || q.RequiresSession == requiresSession.Value)
                        .OrderBy(q => q.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(q => (object)new
                        {
                            q.Name,
                            q.ActiveMessageCount,
                            q.DeadLetterCount,
                            q.ScheduledCount,
                            q.SizeInBytes,
                            q.RequiresSession,
                            q.MaxDeliveryCount,
                            q.AccessedAt
                        })
                        .ToList();
                }

                IReadOnlyList<object>? topicsResult = null;
                IReadOnlyList<object>? subscriptionsResult = null;

                if (normalizedKind is "all" or "topics" or "subscriptions")
                {
                    var topics = (await resolved.Operations.GetTopicsAsync(ct))
                        .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (normalizedKind is "all" or "topics")
                    {
                        topicsResult = topics
                            .Where(t => MatchesName(t.Name))
                            .Select(t => (object)new
                            {
                                t.Name,
                                t.SubscriptionCount,
                                t.SizeInBytes,
                                t.AccessedAt,
                                t.EnablePartitioning
                            })
                            .ToList();
                    }

                    if (normalizedKind is "all" or "subscriptions")
                    {
                        var targetTopics = string.IsNullOrWhiteSpace(topicName)
                            ? topics.Select(t => t.Name).ToList()
                            : [topicName.Trim()];

                        var allSubs = new List<SubscriptionInfo>();
                        foreach (var tName in targetTopics)
                        {
                            var subs = await resolved.Operations.GetSubscriptionsAsync(tName, ct);
                            allSubs.AddRange(subs);
                        }

                        subscriptionsResult = allSubs
                            .Where(s => MatchesName(s.Name) || MatchesName($"{s.TopicName}/{s.Name}"))
                            .Where(s => !onlyWithDeadLetters || s.DeadLetterCount > 0)
                            .Where(s => !onlyWithActiveMessages || s.ActiveMessageCount > 0)
                            .Where(s => !requiresSession.HasValue || s.RequiresSession == requiresSession.Value)
                            .OrderBy(s => s.TopicName, StringComparer.OrdinalIgnoreCase)
                            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                            .Select(s => (object)new
                            {
                                s.TopicName,
                                s.Name,
                                entityPath = $"{s.TopicName}/{s.Name}",
                                s.ActiveMessageCount,
                                s.DeadLetterCount,
                                s.RequiresSession,
                                s.MaxDeliveryCount,
                                s.AccessedAt
                            })
                            .ToList();
                    }
                }

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    environment = resolved.Environment,
                    queues = queuesResult,
                    topics = topicsResult,
                    subscriptions = subscriptionsResult
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "get_entity_details", Title = "Get Entity Details", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Returns detailed runtime metrics and configuration properties for a queue, topic, or topic subscription.")]
    public Task<string> GetEntityDetailsAsync(
        [Description("Queue or topic name.")] string entityName,
        [Description("Optional subscription name when inspecting a topic subscription.")] string? subscriptionName = null,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "get_entity_details",
            $"entity={entityName},sub={subscriptionName}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);

                if (!string.IsNullOrWhiteSpace(subscriptionName))
                {
                    var subs = await resolved.Operations.GetSubscriptionsAsync(entityName, ct);
                    var sub = subs.FirstOrDefault(s =>
                        string.Equals(s.Name, subscriptionName.Trim(), StringComparison.OrdinalIgnoreCase));

                    if (sub == null)
                    {
                        throw new McpToolException(
                            "ENTITY_NOT_FOUND",
                            $"Subscription '{subscriptionName}' was not found on topic '{entityName}'.",
                            "Call list_entities(kind='subscriptions', topicName=...) to list valid subscriptions.");
                    }

                    var rules = await resolved.Operations.GetSubscriptionRulesAsync(entityName, sub.Name, ct);
                    return ((object)new
                    {
                        ok = true,
                        connection = resolved.Name,
                        entityType = "Subscription",
                        subscription = sub,
                        rules
                    }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                }

                var queue = await resolved.Operations.GetQueueInfoAsync(entityName, ct);
                if (queue != null)
                {
                    return ((object)new
                    {
                        ok = true,
                        connection = resolved.Name,
                        entityType = "Queue",
                        queue
                    }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                }

                var topic = await resolved.Operations.GetTopicInfoAsync(entityName, ct);
                if (topic != null)
                {
                    var subs = (await resolved.Operations.GetSubscriptionsAsync(topic.Name, ct)).ToList();
                    return ((object)new
                    {
                        ok = true,
                        connection = resolved.Name,
                        entityType = "Topic",
                        topic = new
                        {
                            topic.Name,
                            topic.SizeInBytes,
                            topic.SubscriptionCount,
                            topic.AccessedAt,
                            topic.DefaultMessageTtl,
                            topic.DuplicateDetectionHistoryTimeWindow,
                            topic.MaxSizeInMegabytes,
                            topic.EnablePartitioning,
                            topic.EnableBatchedOperations
                        },
                        subscriptions = subs
                    }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                }

                throw new McpToolException(
                    "ENTITY_NOT_FOUND",
                    $"Queue or topic '{entityName}' was not found in '{resolved.Name}'.",
                    "Call list_entities to inspect available entities.");
            },
            ct);
    }

    [McpServerTool(Name = "list_subscription_rules", Title = "List Subscription Rules", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lists SQL, Correlation, and True filter rules and actions configured on a topic subscription.")]
    public Task<string> ListSubscriptionRulesAsync(
        [Description("Topic name.")] string topicName,
        [Description("Subscription name.")] string subscriptionName,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_subscription_rules",
            $"topic={topicName},sub={subscriptionName}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var rules = await resolved.Operations.GetSubscriptionRulesAsync(topicName, subscriptionName, ct);

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    topicName,
                    subscriptionName,
                    ruleCount = rules.Count,
                    rules
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "list_sessions", Title = "List Active Sessions", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Inspects active sessions and message counts on a session-enabled queue or topic subscription.")]
    public Task<string> ListSessionsAsync(
        [Description("Queue or topic name.")] string entityName,
        [Description("Optional subscription name for a topic subscription.")] string? subscriptionName = null,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_sessions",
            $"entity={entityName},sub={subscriptionName}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);
                var sessions = await resolved.Operations.GetSessionInspectorItemsAsync(entityName, subscriptionName, ct);

                return ((object)new
                {
                    ok = true,
                    connection = resolved.Name,
                    entityName,
                    subscriptionName,
                    sessionCount = sessions.Count,
                    sessions
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }
}
