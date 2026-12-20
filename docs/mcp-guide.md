# BusLane MCP Server Guide

BusLane includes a built-in **Model Context Protocol (MCP)** server (`buslane-mcp`) that lets AI coding and operations assistants (Claude Desktop, Claude Code, VS Code, Cursor, Windsurf, Antigravity, Codex) inspect, triage, and safely operate your Azure Service Bus namespaces using your existing BusLane connections and Azure RBAC credentials—without ever exposing connection strings or SAS keys to the model.

## Quick Setup

1. Open **BusLane -> Settings -> MCP Server**.
2. Choose your target AI client under **Quick client setup** and click **Copy Config**.
3. Paste the generated snippet into your client's MCP config (or run the `claude mcp add` command for Claude Code).
4. Linux: the AppImage runs from a temporary folder, so the copied path stops working once BusLane closes.
5. Optional: Enable **Live desktop bridge** to let agents read your active BusLane tabs, inspect the in-memory Correlation Explorer catalog, and deep-link directly into the BusLane UI.

### Example Client Configurations

**Claude Desktop / Cursor / Antigravity (`mcpServers`):**
```json
{
  "mcpServers": {
    "buslane": {
      "command": "/Applications/BusLane.app/Contents/MacOS/buslane-mcp",
      "args": []
    }
  }
}
```

**Claude Code CLI:**
```bash
claude mcp add buslane -- /Applications/BusLane.app/Contents/MacOS/buslane-mcp
```

**CLI Flags (Narrow Permissions Per Client):**
- `--read-only` / `--mode read-only|standard|full` — caps the maximum permission tier for that client session (never widens beyond BusLane Settings).
- `--connection <name|id|endpoint>` — pins an initial default connection.
- `--deny-production` — force-blocks all mutations against `Production`-tagged connections.
- `--no-bridge` — disables auto-discovery of the running BusLane desktop bridge.

## Security & Safety Model

- **Zero Secret Exposure**: Raw connection strings, `SharedAccessKey` values, bearer tokens, and alert webhook URLs are never returned by tools, resources, or error messages.
- **Read-Only Default**: New installs default to `ReadOnly` mode (discovery, triage, peek, search, DLQ clustering, topology diff, alert evaluation, diagnostics).
- **Tiered Permissions**:
  - `ReadOnly`: Zero broker mutations.
  - `Standard`: Adds send/schedule (including saved templates), replay, DLQ resubmit, peek-lock receive & settlement, non-destructive topology apply, entity create/update, alert rule management.
  - `Full`: Adds two-step confirmed purge, bulk delete, and entity/rule deletion.
- **Production Guardrails**: Mutations on `Production`-tagged connections are blocked unless **Allow Production writes** is explicitly enabled in Settings, and require a two-step `preview`/`dryRun` `confirmationToken` + `acknowledgeProduction=true`. A namespace reached through your Azure account (`azure:<namespaceId>`) takes the tag of any saved connection to the same host; Azure namespaces with no matching saved connection are untagged, so save a tagged connection for every Production namespace.
- **App Lock Protection**: When App Lock is enabled, headless `buslane-mcp` access is blocked by default unless the desktop app is unlocked with the bridge enabled or headless opt-in is explicitly enabled in Settings.
- **Audit Trail**: Every MCP tool call is logged (redacted) to `mcp-audit.jsonl` and can be loaded into BusLane's Log Viewer under the `MCP` source filter.

## Key Tools, Resources & Prompts

- **Triage & Discovery**: `list_connections`, `list_azure_namespaces`, `check_connection_health`, `get_namespace_overview`, `list_entities`, `get_entity_details`, `list_subscription_rules`, `list_sessions`
- **Message Inspection**: `peek_messages`, `search_messages`, `analyze_dead_letters`, `compare_messages`, `trace_correlation`, `capture_live_messages`
- **Templates, Send & Schedule**: `list_message_templates`, `send_message`, `schedule_message`, `list_scheduled_messages`, `manage_scheduled_message`
- **Replay & Remediation**: `preview_replay_message`, `execute_replay_message`, `resubmit_dead_letters`, `list_replay_audit`
- **Peek-Lock Leases**: `receive_locked_messages`, `settle_locked_message`, `list_active_leases`
- **Topology & Admin**: `export_namespace_topology`, `plan_topology_import`, `apply_topology_import`, `manage_entity`, `purge_or_delete_messages`
- **Monitoring & Diagnostics**: `evaluate_alerts`, `manage_alert_rules`, `export_diagnostic_bundle`
- **Live Desktop Bridge**: `get_workspace_context`, `get_correlation_catalog`, `open_in_buslane`
- **Resources (`buslane://`)**: `connections`, `connections/{connection}/overview`, `connections/{connection}/topology`, `connections/{connection}/queues/{queue}`, `connections/{connection}/topics/{topic}/subscriptions/{subscription}`, `templates`, `alerts/rules`, `scheduled`, `audit/replays`, `workspace/active`
- **Built-in Prompts**: `triage_dead_letters`, `investigate_correlation`, `namespace_health_check`, `compare_environments`, `craft_test_message`
