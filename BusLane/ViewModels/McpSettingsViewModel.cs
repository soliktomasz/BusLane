namespace BusLane.ViewModels;

using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using BusLane.Models;
using BusLane.Models.Logging;
using BusLane.Models.Mcp;
using BusLane.Services.Abstractions;
using BusLane.Services.Mcp;
using BusLane.Services.Storage;
using BusLane.ViewModels.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

public sealed record McpClientTargetOption(McpClientTarget Target, string Label);
public sealed record McpConnectionOption(string? Id, string Label);

/// <summary>
/// Manages BusLane MCP Server configuration, client snippet generation, desktop bridge status, and audit inspection inside Settings.
/// </summary>
public partial class McpSettingsViewModel : ViewModelBase
{
    private readonly IPreferencesService _preferences;
    private readonly IConnectionStorageService? _connectionStorage;
    private readonly IMcpDesktopBridgeService? _bridgeService;
    private readonly IMcpAuditLogService? _auditLogService;
    private readonly ILogSink? _logSink;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PermissionModeDescription))]
    [NotifyPropertyChangedFor(nameof(ClientConfigSnippet))]
    private string _permissionMode = nameof(McpPermissionMode.ReadOnly);

    [ObservableProperty] private bool _allowProductionWrites;
    [ObservableProperty] private bool _allowHeadlessWhenAppLocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClientConfigSnippet))]
    private McpConnectionOption? _selectedDefaultConnection;

    [ObservableProperty] private bool _enableDesktopBridge;
    [ObservableProperty] private string _bridgeStatusText = "Stopped";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClientConfigSnippet))]
    private McpClientTargetOption _selectedClientTarget;

    [ObservableProperty] private string _binaryPath;
    [ObservableProperty] private string? _statusMessage;

    public string[] AvailablePermissionModes { get; } =
    [
        nameof(McpPermissionMode.ReadOnly),
        nameof(McpPermissionMode.Standard),
        nameof(McpPermissionMode.Full)
    ];

    public ObservableCollection<McpClientTargetOption> AvailableClientTargets { get; } =
    [
        new(McpClientTarget.ClaudeDesktop, McpClientConfigGenerator.GetDisplayName(McpClientTarget.ClaudeDesktop)),
        new(McpClientTarget.ClaudeCode, McpClientConfigGenerator.GetDisplayName(McpClientTarget.ClaudeCode)),
        new(McpClientTarget.VsCode, McpClientConfigGenerator.GetDisplayName(McpClientTarget.VsCode)),
        new(McpClientTarget.Cursor, McpClientConfigGenerator.GetDisplayName(McpClientTarget.Cursor)),
        new(McpClientTarget.Antigravity, McpClientConfigGenerator.GetDisplayName(McpClientTarget.Antigravity)),
        new(McpClientTarget.Codex, McpClientConfigGenerator.GetDisplayName(McpClientTarget.Codex))
    ];

    public ObservableCollection<McpConnectionOption> AvailableConnections { get; } =
    [
        new(null, "Auto (active desktop tab or single connection)")
    ];

    public string PermissionModeDescription => PermissionMode switch
    {
        nameof(McpPermissionMode.Standard) => "Read-only inspection plus safe writes (send, schedule, replay, DLQ resubmit, lock settlement, topology apply, entity create/update).",
        nameof(McpPermissionMode.Full) => "Full access including two-step confirmed destructive operations (purge, bulk delete, entity/rule delete).",
        _ => "Recommended default: discovery, triage, peek, search, DLQ analysis, topology diff, and diagnostics only. Zero broker mutations."
    };

    public string? BinaryPathWarning { get; } = McpClientConfigGenerator.GetBinaryPathWarning();

    public string ClientConfigSnippet => McpClientConfigGenerator.GenerateSnippet(
        SelectedClientTarget.Target,
        BinaryPath,
        readOnlyFlag: false,
        defaultConnectionName: null);

    public McpSettingsViewModel(
        IPreferencesService preferences,
        IConnectionStorageService? connectionStorage = null,
        IMcpDesktopBridgeService? bridgeService = null,
        IMcpAuditLogService? auditLogService = null,
        ILogSink? logSink = null)
    {
        _preferences = preferences;
        _connectionStorage = connectionStorage;
        _bridgeService = bridgeService;
        _auditLogService = auditLogService;
        _logSink = logSink;

        _selectedClientTarget = AvailableClientTargets[0];
        _binaryPath = McpClientConfigGenerator.ResolveBinaryPath();
        LoadFromPreferences();
        RefreshBridgeStatus();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_connectionStorage == null)
        {
            return;
        }

        var connections = (await _connectionStorage.GetConnectionsAsync())
            .OrderByDescending(c => c.IsFavorite)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AvailableConnections.Clear();
        AvailableConnections.Add(new McpConnectionOption(null, "Auto (active desktop tab or single connection)"));

        foreach (var conn in connections)
        {
            var envSuffix = conn.HasEnvironment ? $" [{conn.EnvironmentDisplayName}]" : string.Empty;
            AvailableConnections.Add(new McpConnectionOption(conn.Id, $"{conn.Name}{envSuffix}"));
        }

        SelectedDefaultConnection = AvailableConnections.FirstOrDefault(o =>
            string.Equals(o.Id, _preferences.McpDefaultConnectionId, StringComparison.OrdinalIgnoreCase))
            ?? AvailableConnections[0];

        RefreshBridgeStatus();
    }

    public void LoadFromPreferences()
    {
        PermissionMode = string.IsNullOrWhiteSpace(_preferences.McpPermissionMode)
            ? nameof(McpPermissionMode.ReadOnly)
            : _preferences.McpPermissionMode;
        AllowProductionWrites = _preferences.McpAllowProductionWrites;
        AllowHeadlessWhenAppLocked = _preferences.McpAllowHeadlessWhenAppLocked;
        EnableDesktopBridge = _preferences.McpEnableDesktopBridge;
        SelectedDefaultConnection = AvailableConnections.FirstOrDefault(o =>
            string.Equals(o.Id, _preferences.McpDefaultConnectionId, StringComparison.OrdinalIgnoreCase))
            ?? AvailableConnections[0];
    }

    public void SaveToPreferences()
    {
        _preferences.McpPermissionMode = PermissionMode;
        _preferences.McpAllowProductionWrites = AllowProductionWrites;
        _preferences.McpAllowHeadlessWhenAppLocked = AllowHeadlessWhenAppLocked;
        _preferences.McpDefaultConnectionId = SelectedDefaultConnection?.Id;
        _preferences.McpEnableDesktopBridge = EnableDesktopBridge;
    }

    public void ResetToDefaults()
    {
        PermissionMode = nameof(McpPermissionMode.ReadOnly);
        AllowProductionWrites = false;
        AllowHeadlessWhenAppLocked = false;
        EnableDesktopBridge = false;
        SelectedDefaultConnection = AvailableConnections.FirstOrDefault();
    }

    public void RefreshBridgeStatus()
    {
        BridgeStatusText = _bridgeService?.StatusText ?? "Stopped";
    }

    [RelayCommand]
    private async Task CopyClientConfigAsync()
    {
        await CopyTextAsync(ClientConfigSnippet, $"Copied {SelectedClientTarget.Label} configuration to clipboard.");
    }

    [RelayCommand]
    private async Task CopyBinaryPathAsync()
    {
        await CopyTextAsync(BinaryPath, "Copied buslane-mcp binary path to clipboard.");
    }

    [RelayCommand]
    private async Task LoadAuditIntoLogViewerAsync()
    {
        if (_auditLogService == null || _logSink == null)
        {
            StatusMessage = "Audit log service is unavailable.";
            return;
        }

        var entries = await _auditLogService.ReadRecentAsync(50);
        if (entries.Count == 0)
        {
            StatusMessage = "No MCP tool calls have been recorded yet.";
            return;
        }

        foreach (var entry in entries.Reverse())
        {
            var level = entry.Outcome switch
            {
                "Error" => LogLevel.Error,
                "Rejected" => LogLevel.Warning,
                _ => LogLevel.Info
            };

            var summary = $"{entry.ToolName} ({entry.Outcome}, {entry.DurationMs}ms)" +
                          (string.IsNullOrWhiteSpace(entry.ConnectionName) ? "" : $" [{entry.ConnectionName}]");
            var details = string.Join(" | ", new[]
            {
                $"Mode={entry.Mode}",
                entry.ParametersSummary,
                entry.ErrorCode,
                entry.Details
            }.Where(static s => !string.IsNullOrWhiteSpace(s)));

            _logSink.Log(new LogEntry(entry.Timestamp.UtcDateTime, LogSource.Mcp, level, summary, details));
        }

        StatusMessage = $"Loaded {entries.Count} recent MCP audit entry(ies) into Log Viewer (filter: MCP).";
    }

    private async Task CopyTextAsync(string text, string successMessage)
    {
        try
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var clipboard = desktop.MainWindow?.Clipboard;
                if (clipboard != null)
                {
                    await clipboard.SetTextAsync(text);
                    StatusMessage = successMessage;
                    return;
                }
            }

            StatusMessage = "Clipboard is unavailable.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to copy: {ex.Message}";
        }
    }
}
