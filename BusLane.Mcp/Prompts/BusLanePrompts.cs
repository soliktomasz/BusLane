namespace BusLane.Mcp.Prompts;

using System.ComponentModel;
using ModelContextProtocol.Server;

[McpServerPromptType]
public sealed class BusLanePrompts
{
    [McpServerPrompt(Name = "triage_dead_letters", Title = "Triage Dead-Letter Queue")]
    [Description("Guided read-only workflow to triage dead-letter messages, cluster root causes, inspect representative payloads, and propose a safe remediation plan.")]
    public static string TriageDeadLetters(
        [Description("Optional connection name or ID.")] string? connection = null,
        [Description("Optional queue or topic name.")] string? entityName = null,
        [Description("Optional topic subscription name.")] string? subscriptionName = null)
    {
        var connHint = string.IsNullOrWhiteSpace(connection) ? "the active/default connection" : $"connection '{connection}'";
        var entityHint = string.IsNullOrWhiteSpace(entityName)
            ? "the highest-priority entities with dead letters (discover via `get_namespace_overview` first)"
            : string.IsNullOrWhiteSpace(subscriptionName)
                ? $"queue '{entityName}'"
                : $"subscription '{entityName}/{subscriptionName}'";

        return $"""
            Perform a dead-letter triage on {connHint}, focusing on {entityHint}:
            1. If no entity was specified, call `get_namespace_overview` to identify the entities with the highest dead-letter backlog and active alerts.
            2. Call `analyze_dead_letters` on the target entity/entities to cluster failures by DeadLetterReason, DeadLetterErrorDescription, Subject, and time window.
            3. Inspect representative payloads and properties from each cluster (use `peek_messages` with `deadLetter: true` if full bodies are needed).
            4. Summarize:
               - Root-cause clusters with counts, percentages, and affected time windows
               - Whether failures look transient (safe to resubmit) vs poison-pill/schema bugs (fix consumer or edit before replay)
               - Specific sequence numbers for each cluster
            5. Do NOT mutate, resubmit, or delete any messages yet. Propose concrete next steps and ask for explicit approval before invoking any write or remediation tool.
            """;
    }

    [McpServerPrompt(Name = "investigate_correlation", Title = "Investigate Correlation Flow")]
    [Description("Traces a CorrelationId or SessionId across queues, topics, subscriptions, and DLQs, diffing payload changes between hops.")]
    public static string InvestigateCorrelation(
        [Description("CorrelationId or SessionId to investigate.")] string correlationId,
        [Description("Optional connection name or ID.")] string? connection = null)
    {
        var connHint = string.IsNullOrWhiteSpace(connection) ? "the active/default connection" : $"connection '{connection}'";

        return $"""
            Investigate end-to-end message flow for correlation/session ID '{correlationId}' on {connHint}:
            1. Call `trace_correlation(correlationId: "{correlationId}")` to gather all matching messages across active queues, subscriptions, dead-letter queues, and the live desktop correlation catalog (if connected).
            2. Present a chronological timeline showing timestamp, entity/subqueue, sequence number, subject, delivery count, and any dead-letter reason.
            3. If multiple messages exist in the flow, call `compare_messages` between consecutive hops (or active vs dead-letter) to highlight body, header, or application-property mutations.
            4. Explain where processing succeeded, where it diverged or failed, and recommend next diagnostic steps.
            """;
    }

    [McpServerPrompt(Name = "namespace_health_check", Title = "Namespace Health Check")]
    [Description("Runs connectivity probes, namespace priority inbox scoring, and alert evaluation to produce an operational health report.")]
    public static string NamespaceHealthCheck(
        [Description("Optional connection name or ID.")] string? connection = null)
    {
        var connHint = string.IsNullOrWhiteSpace(connection) ? "the active/default connection" : $"connection '{connection}'";

        return $"""
            Run a comprehensive read-only health check on {connHint}:
            1. Call `check_connection_health` to verify broker reachability, auth status, and latency.
            2. Call `get_namespace_overview` to inspect total queues/topics/subscriptions, active backlogs, dead-letter queues, scheduled counts, and top priority issues.
            3. Call `evaluate_alerts` to check configured alert rules and active alerts.
            4. Produce a concise executive summary grouped by:
               - Connectivity & latency
               - Critical issues requiring immediate attention (DLQs, alerts)
               - Warnings & growing backlogs
               - Recommended follow-up actions
            """;
    }

    [McpServerPrompt(Name = "compare_environments", Title = "Compare Two Namespace Environments")]
    [Description("Exports topology from a source namespace (e.g. DEV) and runs a non-destructive diff against a target namespace (e.g. PROD) to spot missing entities, setting drift, or subscription rule mismatches.")]
    public static string CompareEnvironments(
        [Description("Source connection name or ID (e.g. DEV).")] string sourceConnection,
        [Description("Target connection name or ID (e.g. STAGING or PROD).")] string targetConnection)
    {
        return $"""
            Compare Azure Service Bus topologies between source '{sourceConnection}' and target '{targetConnection}':
            1. Call `plan_topology_import(sourceConnection: "{sourceConnection}", targetConnection: "{targetConnection}")` (read-only).
            2. Summarize all detected differences grouped by:
               - Missing queues, topics, subscriptions, and rules in target (Create actions)
               - Configuration or rule filter/action drift (Update actions)
               - Entities already aligned (Skip count)
            3. Call out any high-risk differences (session requirements, TTL, max delivery count, forwarding, subscription SQL rules).
            4. Do NOT apply changes unless the user explicitly approves running `apply_topology_import`.
            """;
    }

    [McpServerPrompt(Name = "craft_test_message", Title = "Craft Validated Test Message")]
    [Description("Inspects target entity constraints, saved BusLane templates, and existing sample payloads to draft a valid dry-run test message.")]
    public static string CraftTestMessage(
        [Description("Target queue or topic name.")] string entityName,
        [Description("Optional connection name or ID.")] string? connection = null,
        [Description("Optional saved template name to start from.")] string? templateName = null)
    {
        var connHint = string.IsNullOrWhiteSpace(connection) ? "the active/default connection" : $"connection '{connection}'";
        var templateStep = string.IsNullOrWhiteSpace(templateName)
            ? "Call `list_message_templates` to check if a matching BusLane template already exists."
            : $"Inspect template '{templateName}' via `list_message_templates` to check required {{{{tokens}}}}.";

        return $"""
            Help craft a valid test message for '{entityName}' on {connHint}:
            1. Call `get_entity_details(entityName: "{entityName}")` to inspect constraints (RequiresSession, partitioning, default TTL, max delivery count, subscription rules if it is a topic).
            2. {templateStep}
            3. Optionally peek 1-2 recent messages via `peek_messages(entityName: "{entityName}", count: 2)` to match existing JSON schema, contentType, subject, and application properties.
            4. Validate the drafted message with `send_message(..., dryRun: true)` and show the preview to the user for approval before sending.
            """;
    }
}
