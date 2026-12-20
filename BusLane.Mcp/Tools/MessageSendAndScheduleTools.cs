namespace BusLane.Mcp.Tools;

using System.ComponentModel;
using System.Text.Json;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.ServiceBus;
using BusLane.Services.Storage;
using BusLane.Services.Templates;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class MessageSendAndScheduleTools
{
    private readonly IMcpConnectionResolver _resolver;
    private readonly IMcpPolicyGuard _policy;
    private readonly IMcpConfirmationTokenService _confirmationTokens;
    private readonly ISavedMessageStore _savedMessageStore;
    private readonly IScheduledMessageStore _scheduledStore;
    private readonly IScheduledMessageManagementService _scheduledManagement;
    private readonly TimeProvider _timeProvider;
    private readonly McpToolExecutionContext _exec;

    public MessageSendAndScheduleTools(
        IMcpConnectionResolver resolver,
        IMcpPolicyGuard policy,
        IMcpConfirmationTokenService confirmationTokens,
        ISavedMessageStore savedMessageStore,
        IScheduledMessageStore scheduledStore,
        IScheduledMessageManagementService scheduledManagement,
        TimeProvider timeProvider,
        McpToolExecutionContext exec)
    {
        _resolver = resolver;
        _policy = policy;
        _confirmationTokens = confirmationTokens;
        _savedMessageStore = savedMessageStore;
        _scheduledStore = scheduledStore;
        _scheduledManagement = scheduledManagement;
        _timeProvider = timeProvider;
        _exec = exec;
    }

    [McpServerTool(Name = "list_message_templates", Title = "List Saved Message Templates", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists BusLane saved message templates (saved_messages.json) along with their categories, tags, and extracted {{token}} placeholders.")]
    public Task<string> ListMessageTemplatesAsync(
        [Description("Optional case-insensitive filter matching template name, category, or tags.")] string? query = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_message_templates",
            $"query={query}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var templates = await _savedMessageStore.LoadAsync(ct);

                var filtered = templates
                    .Where(t => string.IsNullOrWhiteSpace(query) ||
                        t.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
                        (t.Category?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ?? false) ||
                        t.Tags.Any(tag => tag.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)))
                    .Select(t => new
                    {
                        t.Id,
                        t.Name,
                        t.Category,
                        t.Tags,
                        t.ContentType,
                        t.Subject,
                        tokens = MessageTemplateEngine.ExtractTokenNames(t),
                        bodyPreview = t.Body.Length > 300 ? t.Body[..300] + "…" : t.Body,
                        t.CreatedAt
                    })
                    .ToList();

                return ((object)new
                {
                    ok = true,
                    count = filtered.Count,
                    templates = filtered
                }, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }

    [McpServerTool(Name = "send_message", Title = "Send Message (or Template)", ReadOnly = false, Idempotent = false, OpenWorld = true)]
    [Description("Sends a message to a queue or topic. Supports raw body or rendering a BusLane saved template with {{token}} substitution. Use dryRun=true to preview and obtain a confirmationToken for Production connections. Requires 'standard' MCP mode.")]
    public Task<string> SendMessageAsync(
        [Description("Target queue or topic name.")] string entityName,
        [Description("Message body text. Optional when templateName is supplied.")] string? body = null,
        [Description("Optional saved message template name or ID to render via MessageTemplateEngine.")] string? templateName = null,
        [Description("Optional JSON object of template token values (e.g. '{\"orderId\":\"123\"}').")] string? templateValuesJson = null,
        [Description("Optional content type (e.g. 'application/json').")] string? contentType = null,
        [Description("Optional correlation ID.")] string? correlationId = null,
        [Description("Optional message ID.")] string? messageId = null,
        [Description("Optional session ID (required for session-enabled queues/subscriptions).")] string? sessionId = null,
        [Description("Optional subject/label.")] string? subject = null,
        [Description("Optional To metadata.")] string? to = null,
        [Description("Optional ReplyTo entity.")] string? replyTo = null,
        [Description("Optional ReplyToSessionId.")] string? replyToSessionId = null,
        [Description("Optional partition key.")] string? partitionKey = null,
        [Description("Optional TTL in seconds.")] int? timeToLiveSeconds = null,
        [Description("Optional JSON object of custom application properties.")] string? propertiesJson = null,
        [Description("Set true to validate and preview the message without sending (also issues a confirmationToken for Production).")] bool dryRun = false,
        [Description("Confirmation token returned by dryRun=true (required when sending to Production).")] string? confirmationToken = null,
        [Description("Explicitly acknowledge sending to a Production-tagged connection.")] bool acknowledgeProduction = false,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "send_message",
            $"entity={entityName},template={templateName},dryRun={dryRun}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var resolved = await _resolver.ResolveAsync(connection, ct);

                var composed = await ComposeMessageAsync(
                    body, templateName, templateValuesJson, contentType, correlationId, messageId,
                    sessionId, subject, to, replyTo, replyToSessionId, partitionKey, timeToLiveSeconds, propertiesJson, ct);

                var fingerprint = McpConfirmationTokenService.BuildFingerprint(
                    resolved.Key, entityName, composed.Body, composed.MessageId, composed.SessionId, composed.CorrelationId);

                if (dryRun)
                {
                    var token = _confirmationTokens.Issue("send_message", fingerprint);
                    return ((object)new
                    {
                        ok = true,
                        dryRun = true,
                        connection = resolved.Name,
                        environment = resolved.Environment,
                        entityName,
                        requiresProductionAck = resolved.Environment == ConnectionEnvironment.Production,
                        confirmationToken = token.Token,
                        confirmationExpiresAt = token.ExpiresAt,
                        preview = composed
                    }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                }

                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    resolved.Environment,
                    "send_message",
                    requiresConfirmation: resolved.Environment == ConnectionEnvironment.Production,
                    confirmationToken: confirmationToken,
                    confirmationFingerprint: fingerprint,
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                await resolved.Operations.SendMessageAsync(
                    entityName,
                    composed.Body,
                    composed.Properties,
                    composed.ContentType,
                    composed.CorrelationId,
                    composed.MessageId,
                    composed.SessionId,
                    composed.Subject,
                    composed.To,
                    composed.ReplyTo,
                    composed.ReplyToSessionId,
                    composed.PartitionKey,
                    composed.TimeToLive,
                    scheduledEnqueueTime: null,
                    ct);

                return ((object)new
                {
                    ok = true,
                    sent = true,
                    connection = resolved.Name,
                    environment = resolved.Environment,
                    entityName,
                    messageId = composed.MessageId,
                    correlationId = composed.CorrelationId,
                    sessionId = composed.SessionId
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "schedule_message", Title = "Schedule Future Message", ReadOnly = false, Idempotent = false, OpenWorld = true)]
    [Description("Schedules a message for future UTC enqueue on a queue or topic and records it in BusLane's local scheduled-message index. Requires 'standard' MCP mode.")]
    public Task<string> ScheduleMessageAsync(
        [Description("Target queue or topic name.")] string entityName,
        [Description("Future UTC enqueue time in ISO-8601 format (e.g. '2026-12-18T14:00:00Z').")] DateTimeOffset scheduledEnqueueTime,
        [Description("Message body text. Optional when templateName is supplied.")] string? body = null,
        [Description("Optional saved message template name or ID.")] string? templateName = null,
        [Description("Optional JSON object of template token values.")] string? templateValuesJson = null,
        [Description("Optional content type.")] string? contentType = null,
        [Description("Optional correlation ID.")] string? correlationId = null,
        [Description("Optional message ID.")] string? messageId = null,
        [Description("Optional session ID.")] string? sessionId = null,
        [Description("Optional subject/label.")] string? subject = null,
        [Description("Optional JSON object of custom application properties.")] string? propertiesJson = null,
        [Description("Set true to preview without scheduling.")] bool dryRun = false,
        [Description("Confirmation token from dryRun=true (required for Production).")] string? confirmationToken = null,
        [Description("Explicitly acknowledge scheduling on a Production connection.")] bool acknowledgeProduction = false,
        [Description("Optional connection name, ID, endpoint, or 'azure:<namespaceId>'.")] string? connection = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "schedule_message",
            $"entity={entityName},scheduledAt={scheduledEnqueueTime:O},dryRun={dryRun}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);

                if (scheduledEnqueueTime <= _timeProvider.GetUtcNow())
                {
                    throw new McpToolException(
                        "INVALID_SCHEDULE_TIME",
                        "scheduledEnqueueTime must be in the future (UTC).");
                }

                var resolved = await _resolver.ResolveAsync(connection, ct);
                var composed = await ComposeMessageAsync(
                    body, templateName, templateValuesJson, contentType, correlationId, messageId,
                    sessionId, subject, null, null, null, null, null, propertiesJson, ct);

                var fingerprint = McpConfirmationTokenService.BuildFingerprint(
                    resolved.Key, entityName, scheduledEnqueueTime.ToUniversalTime().ToString("O"), composed.Body);

                if (dryRun)
                {
                    var token = _confirmationTokens.Issue("schedule_message", fingerprint);
                    return ((object)new
                    {
                        ok = true,
                        dryRun = true,
                        connection = resolved.Name,
                        environment = resolved.Environment,
                        entityName,
                        scheduledEnqueueTime = scheduledEnqueueTime.ToUniversalTime(),
                        confirmationToken = token.Token,
                        confirmationExpiresAt = token.ExpiresAt,
                        preview = composed
                    }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
                }

                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    resolved.Environment,
                    "schedule_message",
                    requiresConfirmation: resolved.Environment == ConnectionEnvironment.Production,
                    confirmationToken: confirmationToken,
                    confirmationFingerprint: fingerprint,
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                var seqNumber = await resolved.Operations.ScheduleMessageAsync(
                    entityName,
                    composed.Body,
                    composed.Properties,
                    scheduledEnqueueTime.ToUniversalTime(),
                    composed.ContentType,
                    composed.CorrelationId,
                    composed.MessageId,
                    composed.SessionId,
                    composed.Subject,
                    ct: ct);

                var now = _timeProvider.GetUtcNow();
                var entry = new ScheduledMessageIndexEntry
                {
                    ConnectionId = resolved.ConnectionId ?? resolved.NamespaceId ?? resolved.Key,
                    ConnectionName = resolved.Name,
                    NamespaceEndpoint = resolved.Endpoint,
                    NamespaceResourceId = resolved.NamespaceId,
                    Environment = resolved.Environment,
                    ConnectionKind = resolved.Mode == ConnectionMode.AzureAccount
                        ? ScheduledMessageConnectionKind.AzureCredential
                        : ScheduledMessageConnectionKind.ConnectionString,
                    EntityName = entityName,
                    SequenceNumber = seqNumber,
                    ScheduledEnqueueTime = scheduledEnqueueTime.ToUniversalTime(),
                    CreatedAt = now,
                    UpdatedAt = now,
                    MessageId = composed.MessageId,
                    CorrelationId = composed.CorrelationId,
                    Subject = composed.Subject,
                    BodyPreview = composed.Body.Length > 200 ? composed.Body[..200] + "…" : composed.Body,
                    SearchableProperties = composed.Properties?.ToDictionary(
                        kvp => kvp.Key,
                        kvp => kvp.Value?.ToString() ?? string.Empty) ?? new Dictionary<string, string>()
                };

                var payload = new ScheduledMessagePayload(
                    composed.Body,
                    composed.ContentType,
                    composed.CorrelationId,
                    composed.MessageId,
                    composed.SessionId,
                    composed.Subject,
                    composed.To,
                    composed.ReplyTo,
                    composed.ReplyToSessionId,
                    composed.PartitionKey,
                    composed.TimeToLive,
                    composed.Properties?.ToDictionary(
                        kvp => kvp.Key,
                        kvp => ScheduledMessagePropertyValue.FromObject(kvp.Value))
                    ?? new Dictionary<string, ScheduledMessagePropertyValue>());

                await _scheduledStore.AddAsync(entry, payload, ct);

                return ((object)new
                {
                    ok = true,
                    scheduled = true,
                    recordId = entry.RecordId,
                    sequenceNumber = seqNumber,
                    scheduledEnqueueTime = scheduledEnqueueTime.ToUniversalTime(),
                    connection = resolved.Name,
                    entityName
                }, resolved.Name, (ConnectionEnvironment?)resolved.Environment);
            },
            ct);
    }

    [McpServerTool(Name = "list_scheduled_messages", Title = "List Scheduled Messages", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists messages scheduled through BusLane from the local scheduled-message index with their resolved local state.")]
    public Task<string> ListScheduledMessagesAsync(
        [Description("Optional connection name or entity name substring filter.")] string? filter = null,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "list_scheduled_messages",
            $"filter={filter}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var entries = await _scheduledManagement.RefreshAsync(ct);

                var filtered = entries
                    .Where(e => string.IsNullOrWhiteSpace(filter) ||
                        e.Entry.EntityName.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) ||
                        e.Entry.ConnectionName.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) ||
                        (e.Entry.MessageId?.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) ?? false))
                    .Select(e => new
                    {
                        e.Entry.RecordId,
                        e.Entry.ConnectionName,
                        e.Entry.Environment,
                        e.Entry.EntityName,
                        e.Entry.SequenceNumber,
                        e.Entry.ScheduledEnqueueTime,
                        e.Entry.MessageId,
                        e.Entry.CorrelationId,
                        e.Entry.Subject,
                        e.Entry.BodyPreview,
                        e.Entry.Status,
                        e.LocalState,
                        e.IsStale
                    })
                    .ToList();

                return ((object)new
                {
                    ok = true,
                    count = filtered.Count,
                    scheduledMessages = filtered
                }, (string?)null, (ConnectionEnvironment?)null);
            },
            ct);
    }

    [McpServerTool(Name = "manage_scheduled_message", Title = "Cancel or Reschedule Scheduled Message", ReadOnly = false, Destructive = true, OpenWorld = true)]
    [Description("Cancels or reschedules a BusLane-indexed scheduled message by recordId (or entityName + sequenceNumber). Requires 'standard' MCP mode.")]
    public Task<string> ManageScheduledMessageAsync(
        [Description("Action: 'cancel' or 'reschedule'.")] string action,
        [Description("RecordId from list_scheduled_messages.")] string recordId,
        [Description("New future UTC ISO-8601 enqueue time (required when action='reschedule').")] DateTimeOffset? newScheduledTime = null,
        [Description("Set true to preview impact and generate a confirmationToken.")] bool dryRun = false,
        [Description("Confirmation token from dryRun=true (required for Production).")] string? confirmationToken = null,
        [Description("Explicitly acknowledge mutating a Production scheduled message.")] bool acknowledgeProduction = false,
        CancellationToken ct = default)
    {
        return _exec.ExecuteAsync(
            "manage_scheduled_message",
            $"action={action},recordId={recordId},dryRun={dryRun}",
            async () =>
            {
                await _policy.EnsureAccessAllowedAsync(ct);
                var normalized = (action ?? string.Empty).Trim().ToLowerInvariant();
                if (normalized is not ("cancel" or "reschedule"))
                {
                    throw new McpToolException("INVALID_ACTION", "action must be 'cancel' or 'reschedule'.");
                }

                var entries = await _scheduledManagement.RefreshAsync(ct);
                var match = entries.FirstOrDefault(e =>
                    string.Equals(e.Entry.RecordId, recordId?.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new McpToolException("SCHEDULED_RECORD_NOT_FOUND", $"Scheduled record '{recordId}' was not found.", "Call list_scheduled_messages to inspect available recordIds.");

                var fingerprint = McpConfirmationTokenService.BuildFingerprint(
                    normalized, match.Entry.RecordId, newScheduledTime?.ToUniversalTime().ToString("O"));

                if (dryRun)
                {
                    var token = _confirmationTokens.Issue("manage_scheduled_message", fingerprint);
                    return ((object)new
                    {
                        ok = true,
                        dryRun = true,
                        action = normalized,
                        record = match.Entry.RecordId,
                        match.Entry.ConnectionName,
                        match.Entry.Environment,
                        match.Entry.EntityName,
                        match.Entry.SequenceNumber,
                        currentScheduledTime = match.Entry.ScheduledEnqueueTime,
                        newScheduledTime,
                        confirmationToken = token.Token,
                        confirmationExpiresAt = token.ExpiresAt
                    }, match.Entry.ConnectionName, (ConnectionEnvironment?)match.Entry.Environment);
                }

                await _policy.EnsureOperationAllowedAsync(
                    McpPermissionMode.Standard,
                    match.Entry.Environment,
                    "manage_scheduled_message",
                    requiresConfirmation: match.Entry.Environment == ConnectionEnvironment.Production,
                    confirmationToken: confirmationToken,
                    confirmationFingerprint: fingerprint,
                    acknowledgeProduction: acknowledgeProduction,
                    ct: ct);

                var request = new ScheduledMessageActionRequest(
                    match.Entry,
                    IsConfirmed: true,
                    IsProductionAcknowledged: acknowledgeProduction,
                    NewScheduledTime: newScheduledTime?.ToUniversalTime());

                var result = normalized == "cancel"
                    ? await _scheduledManagement.CancelAsync(request, ct)
                    : await _scheduledManagement.RescheduleAsync(request, ct);

                return ((object)new
                {
                    ok = result.IsSuccess,
                    action = normalized,
                    result.Message,
                    result.IsPartialFailure,
                    status = result.Entry.Status,
                    sequenceNumber = result.Entry.SequenceNumber,
                    replacementRecordId = result.Entry.ReplacementRecordId
                }, match.Entry.ConnectionName, (ConnectionEnvironment?)match.Entry.Environment);
            },
            ct);
    }

    private sealed record ComposedMessage(
        string Body,
        string? ContentType,
        string? CorrelationId,
        string? MessageId,
        string? SessionId,
        string? Subject,
        string? To,
        string? ReplyTo,
        string? ReplyToSessionId,
        string? PartitionKey,
        TimeSpan? TimeToLive,
        IDictionary<string, object>? Properties);

    private async Task<ComposedMessage> ComposeMessageAsync(
        string? body,
        string? templateName,
        string? templateValuesJson,
        string? contentType,
        string? correlationId,
        string? messageId,
        string? sessionId,
        string? subject,
        string? to,
        string? replyTo,
        string? replyToSessionId,
        string? partitionKey,
        int? timeToLiveSeconds,
        string? propertiesJson,
        CancellationToken ct)
    {
        SavedMessage? rendered = null;
        if (!string.IsNullOrWhiteSpace(templateName))
        {
            var templates = await _savedMessageStore.LoadAsync(ct);
            var template = templates.FirstOrDefault(t =>
                string.Equals(t.Id, templateName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.Name, templateName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpToolException(
                    "TEMPLATE_NOT_FOUND",
                    $"Saved message template '{templateName}' was not found.",
                    "Call list_message_templates to inspect available templates.");

            var tokenValues = ParseStringDictionary(templateValuesJson);
            var missing = MessageTemplateEngine.FindMissingTokenValues(template, tokenValues);
            if (missing.Count > 0)
            {
                throw new McpToolException(
                    "MISSING_TEMPLATE_TOKENS",
                    $"Template '{template.Name}' is missing required token values: {string.Join(", ", missing)}.",
                    "Pass templateValuesJson containing values for every listed token.");
            }

            rendered = MessageTemplateEngine.Apply(template, tokenValues);
        }

        var finalBody = body ?? rendered?.Body;
        if (string.IsNullOrWhiteSpace(finalBody))
        {
            throw new McpToolException("INVALID_ARGUMENT", "Either body or templateName must provide a non-empty message body.");
        }

        var mergedProps = new Dictionary<string, object>(StringComparer.Ordinal);
        if (rendered?.CustomProperties != null)
        {
            foreach (var kvp in rendered.CustomProperties)
            {
                mergedProps[kvp.Key] = kvp.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(propertiesJson))
        {
            foreach (var kvp in ParseObjectDictionary(propertiesJson))
            {
                mergedProps[kvp.Key] = kvp.Value;
            }
        }

        var ttl = timeToLiveSeconds.HasValue
            ? TimeSpan.FromSeconds(Math.Max(1, timeToLiveSeconds.Value))
            : rendered?.TimeToLive;

        return new ComposedMessage(
            finalBody,
            contentType ?? rendered?.ContentType ?? "application/json",
            correlationId ?? rendered?.CorrelationId,
            messageId ?? rendered?.MessageId,
            sessionId ?? rendered?.SessionId,
            subject ?? rendered?.Subject,
            to ?? rendered?.To,
            replyTo ?? rendered?.ReplyTo,
            replyToSessionId ?? rendered?.ReplyToSessionId,
            partitionKey ?? rendered?.PartitionKey,
            ttl,
            mergedProps.Count > 0 ? mergedProps : null);
    }

    private static IReadOnlyDictionary<string, string?> ParseStringDictionary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
            return dict ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException ex)
        {
            throw new McpToolException("INVALID_JSON", $"Failed to parse templateValuesJson: {ex.Message}");
        }
    }

    private static Dictionary<string, object> ParseObjectDictionary(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new McpToolException("INVALID_JSON", "propertiesJson must be a JSON object.");
            }

            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                result[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.Number when prop.Value.TryGetInt64(out var l) => l,
                    JsonValueKind.Number => prop.Value.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => prop.Value.GetRawText()
                };
            }
            return result;
        }
        catch (JsonException ex)
        {
            throw new McpToolException("INVALID_JSON", $"Failed to parse propertiesJson: {ex.Message}");
        }
    }
}
