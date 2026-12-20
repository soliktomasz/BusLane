namespace BusLane.Mcp.Infrastructure;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.Infrastructure;
using BusLane.Services.Mcp;

/// <summary>
/// Typed domain exception converted into structured, secret-redacted MCP tool errors.
/// </summary>
public sealed class McpToolException : Exception
{
    public string Code { get; }
    public string? Hint { get; }
    public bool Retryable { get; }

    public McpToolException(string code, string message, string? hint = null, bool retryable = false)
        : base(message)
    {
        Code = code;
        Hint = hint;
        Retryable = retryable;
    }
}

public sealed record McpErrorPayload(
    bool Ok,
    string Code,
    string Message,
    string? Hint = null,
    bool Retryable = false);

public sealed record McpMessageDto(
    string MessageId,
    long SequenceNumber,
    DateTimeOffset EnqueuedTime,
    int DeliveryCount,
    string? CorrelationId,
    string? SessionId,
    string? ContentType,
    string? Subject,
    string? To,
    string? ReplyTo,
    string? ReplyToSessionId,
    string? PartitionKey,
    TimeSpan? TimeToLive,
    DateTimeOffset? ScheduledEnqueueTime,
    DateTimeOffset? ExpiresAt,
    string? DeadLetterSource,
    string? DeadLetterReason,
    string? DeadLetterErrorDescription,
    string Body,
    int BodyByteLength,
    bool BodyTruncated,
    bool IsBodyIntact,
    IReadOnlyDictionary<string, object?> Properties);

/// <summary>
/// Shared serialization, body formatting, secret redaction, and audit logging helpers for MCP tools.
/// </summary>
public sealed class McpToolExecutionContext
{
    public const int DefaultMaxBodyChars = 4096;
    public const int AbsoluteMaxBodyChars = 65536;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private sealed class CallTarget
    {
        public string? Name;
        public ConnectionEnvironment? Environment;
    }

    private static readonly AsyncLocal<CallTarget?> CurrentTarget = new();

    private readonly IMcpPolicyGuard _policy;
    private readonly IMcpAuditLogService _auditLog;
    private readonly ISecretRedactor _redactor;
    private readonly TimeProvider _timeProvider;

    public McpToolExecutionContext(
        IMcpPolicyGuard policy,
        IMcpAuditLogService auditLog,
        ISecretRedactor redactor,
        TimeProvider timeProvider)
    {
        _policy = policy;
        _auditLog = auditLog;
        _redactor = redactor;
        _timeProvider = timeProvider;
    }

    public async Task<string> ExecuteAsync<T>(
        string toolName,
        string? parametersSummary,
        Func<Task<(T Result, string? ConnectionName, ConnectionEnvironment? Environment)>> action,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var target = new CallTarget();
        CurrentTarget.Value = target;
        var mode = _policy.GetEffectiveMode();

        try
        {
            var outcome = await action();
            var connectionName = outcome.ConnectionName;
            var environment = outcome.Environment;
            sw.Stop();

            await TryAuditAsync(new McpAuditEntry(
                _timeProvider.GetUtcNow(),
                toolName,
                "Success",
                sw.ElapsedMilliseconds,
                mode,
                connectionName,
                environment,
                parametersSummary), ct);

            var serialized = JsonSerializer.Serialize(outcome.Result, JsonOptions);
            return _redactor.RedactSecrets(serialized) ?? serialized;
        }
        catch (McpToolException ex)
        {
            sw.Stop();
            var safeMessage = _redactor.RedactSecrets(ex.Message) ?? ex.Message;
            var safeHint = _redactor.RedactSecrets(ex.Hint);

            await TryAuditAsync(new McpAuditEntry(
                _timeProvider.GetUtcNow(),
                toolName,
                "Rejected",
                sw.ElapsedMilliseconds,
                mode,
                target.Name,
                target.Environment,
                parametersSummary,
                ex.Code,
                safeMessage), ct);

            return JsonSerializer.Serialize(
                new McpErrorPayload(false, ex.Code, safeMessage, safeHint, ex.Retryable),
                JsonOptions);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            sw.Stop();
            await TryAuditAsync(new McpAuditEntry(
                _timeProvider.GetUtcNow(),
                toolName,
                "Cancelled",
                sw.ElapsedMilliseconds,
                mode,
                target.Name,
                target.Environment,
                parametersSummary,
                "CANCELLED"), CancellationToken.None);

            return JsonSerializer.Serialize(
                new McpErrorPayload(false, "CANCELLED", "The operation was cancelled.", Retryable: true),
                JsonOptions);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var safeMessage = _redactor.RedactSecrets(ex.Message) ?? "An unexpected error occurred.";
            var hint = BuildHint(ex);

            await TryAuditAsync(new McpAuditEntry(
                _timeProvider.GetUtcNow(),
                toolName,
                "Error",
                sw.ElapsedMilliseconds,
                mode,
                target.Name,
                target.Environment,
                parametersSummary,
                "OPERATION_FAILED",
                safeMessage), CancellationToken.None);

            return JsonSerializer.Serialize(
                new McpErrorPayload(false, "OPERATION_FAILED", safeMessage, hint, Retryable: false),
                JsonOptions);
        }
    }

    /// <summary>
    /// Records the connection the current tool call targets, so rejected and failed calls are audited with it.
    /// </summary>
    public static void RecordTarget(string name, ConnectionEnvironment environment)
    {
        if (CurrentTarget.Value is { } target)
        {
            target.Name = name;
            target.Environment = environment;
        }
    }

    public static McpMessageDto ToMessageDto(MessageInfo message, int maxBodyChars = DefaultMaxBodyChars)
    {
        var clampedMax = Math.Clamp(maxBodyChars, 64, AbsoluteMaxBodyChars);
        var body = message.Body ?? string.Empty;
        var byteLength = message.RawBody?.ToMemory().Length ?? Encoding.UTF8.GetByteCount(body);
        var truncated = body.Length > clampedMax;
        var displayBody = truncated ? body[..clampedMax] + "… [truncated]" : body;

        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (message.Properties != null)
        {
            foreach (var kvp in message.Properties)
            {
                props[kvp.Key] = kvp.Value;
            }
        }

        return new McpMessageDto(
            message.MessageId,
            message.SequenceNumber,
            message.EnqueuedTime,
            message.DeliveryCount,
            message.CorrelationId,
            message.SessionId,
            message.ContentType,
            message.Subject,
            message.To,
            message.ReplyTo,
            message.ReplyToSessionId,
            message.PartitionKey,
            message.TimeToLive,
            message.ScheduledEnqueueTime,
            message.ExpiresAt,
            message.DeadLetterSource,
            message.DeadLetterReason,
            message.DeadLetterErrorDescription,
            displayBody,
            byteLength,
            truncated,
            message.IsBodyIntact,
            props);
    }

    public static string SerializeJson<T>(T payload, ISecretRedactor? redactor = null)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return (redactor ?? SecretRedactor.Instance).RedactSecrets(json) ?? json;
    }

    private async Task TryAuditAsync(McpAuditEntry entry, CancellationToken ct)
    {
        try
        {
            await _auditLog.AppendAsync(entry, ct);
        }
        catch
        {
            // Never let audit I/O failures mask tool results.
        }
    }

    private static string? BuildHint(Exception ex)
    {
        var msg = ex.Message;
        if (msg.Contains("session", StringComparison.OrdinalIgnoreCase))
        {
            return "This entity may require sessions. Call list_sessions first or pass a sessionId.";
        }

        if (msg.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("ArmClient", StringComparison.OrdinalIgnoreCase))
        {
            return "Authentication failed or expired. Open BusLane and sign in to Azure or verify SAS permissions.";
        }

        if (msg.Contains("MessagingEntityNotFound", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("could not be found", StringComparison.OrdinalIgnoreCase))
        {
            return "Entity was not found. Call list_entities to inspect available queues, topics, and subscriptions.";
        }

        return null;
    }
}
