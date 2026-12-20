namespace BusLane.Services.Abstractions;
/// <summary>
/// Interface for managing user preferences.
/// Provides testability and dependency injection support.
/// </summary>
public interface IPreferencesService
{
    bool ConfirmBeforeDelete { get; set; }
    bool ConfirmBeforePurge { get; set; }
    bool AutoRefreshMessages { get; set; }
    int AutoRefreshIntervalSeconds { get; set; }
    int DefaultMessageCount { get; set; }
    int MessagesPerPage { get; set; }
    bool ShowDeadLetterBadges { get; set; }
    bool ShowTopicActionButtons { get; set; }
    bool EnableMessagePreview { get; set; }
    bool ShowNavigationPanel { get; set; }
    bool ShowTerminalPanel { get; set; }
    bool TerminalIsDocked { get; set; }
    double TerminalDockHeight { get; set; }
    string? TerminalWindowBoundsJson { get; set; }
    string Theme { get; set; }
    string Design { get; set; }
    int LiveStreamPollingIntervalSeconds { get; set; }

    // Session persistence
    bool RestoreTabsOnStartup { get; set; }
    string OpenTabsJson { get; set; }
    string PinnedEntitiesJson { get; set; }
    bool HasSeenIntroduction { get; set; }

    // Privacy
    bool EnableTelemetry { get; set; }

    // Update preferences
    bool AutoCheckForUpdates { get; set; }
    string? SkippedUpdateVersion { get; set; }
    DateTime? UpdateRemindLaterDate { get; set; }
    string? LastSeenVersion { get; set; }

    // MCP server preferences
    string McpPermissionMode { get; set; }
    bool McpAllowProductionWrites { get; set; }
    bool McpAllowHeadlessWhenAppLocked { get; set; }
    string? McpDefaultConnectionId { get; set; }
    bool McpEnableDesktopBridge { get; set; }
    int McpDesktopBridgePort { get; set; }

    void Save();
    void Load();
    event EventHandler? PreferencesChanged;
}
