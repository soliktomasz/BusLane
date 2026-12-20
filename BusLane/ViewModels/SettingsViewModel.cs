namespace BusLane.ViewModels;

using System.Diagnostics;
using BusLane.Models.Logging;
using BusLane.Models.Update;
using BusLane.Models.Security;
using BusLane.Services.Abstractions;
using BusLane.Services.Diagnostics;
using BusLane.Services.Mcp;
using BusLane.Services.Security;
using BusLane.Services.Storage;
using BusLane.Services.Update;
using BusLane.Styling;
using BusLane.ViewModels.Core;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

public partial class SettingsViewModel : ViewModelBase, IDisposable
{
    private readonly Action _onClose;
    private readonly MainWindowViewModel? _mainViewModel;
    private readonly IPreferencesService _preferencesService;
    private readonly IUpdateService? _updateService;
    private readonly IDiagnosticBundleService? _diagnosticBundleService;
    private string _originalTheme = "Light";
    private string _originalDesign = AppThemes.ClassicDesign;
    private bool _isLoading;
    private bool _disposed;

    [ObservableProperty] private bool _confirmBeforeDelete = true;
    [ObservableProperty] private bool _confirmBeforePurge = true;
    [ObservableProperty] private bool _autoRefreshMessages;
    [ObservableProperty] private int _autoRefreshIntervalSeconds = 30;
    [ObservableProperty] private int _defaultMessageCount = 100;
    [ObservableProperty] private int _messagesPerPage = 100;
    [ObservableProperty] private bool _showDeadLetterBadges = true;
    [ObservableProperty] private bool _showTopicActionButtons = true;
    [ObservableProperty] private bool _enableMessagePreview = true;
    [ObservableProperty] private string _theme = "Light";
    [ObservableProperty] private string _design = AppThemes.ClassicDesign;
    [ObservableProperty] private bool _restoreTabsOnStartup = true;
    [ObservableProperty] private bool _enableTelemetry;
    [ObservableProperty] private bool _autoCheckForUpdates = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckForUpdates))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    private bool _isCheckingForUpdates;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckForUpdates))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    private bool _isInstallingUpdate;
    [ObservableProperty] private bool _isExportingDiagnosticBundle;
    [ObservableProperty] private string? _diagnosticBundleStatus;
    [ObservableProperty] private string _updateStatusMessage = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckForUpdates))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    private bool _canSelfUpdate = true;

    public string[] AvailableThemes { get; } = ["Light", "Dark", "System"];
    public string[] AvailableDesigns { get; } = [AppThemes.ClassicDesign, AppThemes.ZedDesign];
    public int[] AvailableMessageCounts { get; } = [25, 50, 100, 200, 500];
    public int[] MessagesPerPageOptions { get; } = [25, 50, 100];
    public int[] AvailableRefreshIntervals { get; } = [10, 30, 60, 120, 300];
    public AppLockSettingsViewModel AppLockSettings { get; }
    public McpSettingsViewModel McpSettings { get; }
    /// <summary>
    /// Gets whether a manual update check can run for this build while no update operation is already active.
    /// </summary>
    public bool CanCheckForUpdates => CanSelfUpdate && !IsCheckingForUpdates && !IsInstallingUpdate;

    /// <summary>
    /// Gets whether Settings should show the update install action for an available or ready-to-restart update.
    /// </summary>
    public bool ShowUpdateInstallAction => _updateService?.Status is UpdateStatus.UpdateAvailable or UpdateStatus.ReadyToRestart;

    /// <summary>
    /// Gets whether the current update can be downloaded or installed while self-update is available and idle.
    /// </summary>
    public bool CanInstallUpdate => CanSelfUpdate && !IsCheckingForUpdates && !IsInstallingUpdate && ShowUpdateInstallAction;

    /// <summary>
    /// Gets the install action label, using "Install and Restart" when staged and "Download update" otherwise.
    /// </summary>
    public string UpdateInstallActionText => _updateService?.Status == UpdateStatus.ReadyToRestart
        ? "Install and Restart"
        : "Download update";

    public SettingsViewModel(
        Action onClose,
        IPreferencesService preferencesService,
        IAppLockService appLockService,
        IBiometricAuthService biometricAuthService,
        Func<AppLockSnapshot, Task> applyRuntimeSnapshot,
        MainWindowViewModel? mainViewModel = null,
        IUpdateService? updateService = null,
        IDiagnosticBundleService? diagnosticBundleService = null,
        IConnectionStorageService? connectionStorage = null,
        IMcpDesktopBridgeService? mcpDesktopBridgeService = null,
        IMcpAuditLogService? mcpAuditLogService = null,
        ILogSink? logSink = null)
    {
        _onClose = onClose;
        _preferencesService = preferencesService;
        _mainViewModel = mainViewModel;
        _updateService = updateService;
        _diagnosticBundleService = diagnosticBundleService;
        AppLockSettings = new AppLockSettingsViewModel(appLockService, biometricAuthService, applyRuntimeSnapshot);
        McpSettings = new McpSettingsViewModel(
            preferencesService,
            connectionStorage,
            mcpDesktopBridgeService,
            mcpAuditLogService,
            logSink);

        if (_updateService != null)
        {
            _updateService.StatusChanged += OnUpdateStatusChanged;
        }

        // Capture original theme BEFORE loading to avoid any binding interference
        _originalTheme = preferencesService.Theme;
        _originalDesign = preferencesService.Design;

        LoadSettings();

        // Schedule the end of loading state to happen after UI bindings are established
        Dispatcher.UIThread.Post(() => _isLoading = false, DispatcherPriority.Loaded);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await AppLockSettings.InitializeAsync(ct);
        await McpSettings.InitializeAsync(ct);
    }

    partial void OnThemeChanged(string value)
    {
        // Skip theme preview during initial load, binding initialization, or dialog closing
        // Also skip if value is null/empty (can happen during binding teardown)
        if (_isLoading || string.IsNullOrEmpty(value))
            return;

        // Apply theme immediately as preview when user changes it
        App.Instance?.ApplyTheme(value, Design);
    }

    partial void OnDesignChanged(string value)
    {
        // Same preview rules as OnThemeChanged
        if (_isLoading || string.IsNullOrEmpty(value))
            return;

        App.Instance?.ApplyTheme(Theme, value);
    }

    private void LoadSettings()
    {
        _isLoading = true;

        try
        {
            ConfirmBeforeDelete = _preferencesService.ConfirmBeforeDelete;
            ConfirmBeforePurge = _preferencesService.ConfirmBeforePurge;
            AutoRefreshMessages = _preferencesService.AutoRefreshMessages;
            AutoRefreshIntervalSeconds = _preferencesService.AutoRefreshIntervalSeconds;
            DefaultMessageCount = _preferencesService.DefaultMessageCount;
            MessagesPerPage = _preferencesService.MessagesPerPage;
            ShowDeadLetterBadges = _preferencesService.ShowDeadLetterBadges;
            ShowTopicActionButtons = _preferencesService.ShowTopicActionButtons;
            EnableMessagePreview = _preferencesService.EnableMessagePreview;
            Theme = _preferencesService.Theme;
            Design = _preferencesService.Design;
            RestoreTabsOnStartup = _preferencesService.RestoreTabsOnStartup;
            EnableTelemetry = _preferencesService.EnableTelemetry;
            AutoCheckForUpdates = _preferencesService.AutoCheckForUpdates;
            McpSettings.LoadFromPreferences();
            RefreshUpdateStatus();
            // Note: _isLoading is set to false via Dispatcher in constructor (normal case)
        }
        catch
        {
            // If loading fails, reset _isLoading immediately to avoid stuck state
            _isLoading = false;
            throw;
        }
    }

    [RelayCommand]
    private void SaveSettings()
    {
        // Store the theme we want to keep
        var themeToApply = Theme;
        var designToApply = Design;

        _preferencesService.ConfirmBeforeDelete = ConfirmBeforeDelete;
        _preferencesService.ConfirmBeforePurge = ConfirmBeforePurge;
        _preferencesService.AutoRefreshMessages = AutoRefreshMessages;
        _preferencesService.AutoRefreshIntervalSeconds = AutoRefreshIntervalSeconds;
        _preferencesService.DefaultMessageCount = DefaultMessageCount;
        _preferencesService.MessagesPerPage = MessagesPerPage;
        _preferencesService.ShowDeadLetterBadges = ShowDeadLetterBadges;
        _preferencesService.ShowTopicActionButtons = ShowTopicActionButtons;
        _preferencesService.EnableMessagePreview = EnableMessagePreview;
        _preferencesService.Theme = themeToApply;
        _preferencesService.Design = designToApply;
        _preferencesService.RestoreTabsOnStartup = RestoreTabsOnStartup;
        _preferencesService.EnableTelemetry = EnableTelemetry;
        _preferencesService.AutoCheckForUpdates = AutoCheckForUpdates;
        McpSettings.SaveToPreferences();
        _preferencesService.Save();
        
        // Close the dialog
        _onClose();
        
        // Notify main view model about settings changes
        _mainViewModel?.NotifySettingsChanged();
        
        // Use Dispatcher to re-apply theme after UI has updated
        Dispatcher.UIThread.Post(() =>
        {
            App.Instance?.ApplyTheme(themeToApply, designToApply);
        }, DispatcherPriority.Background);
    }

    [RelayCommand]
    private void Cancel()
    {
        // Block any further theme changes from binding teardown
        _isLoading = true;

        var themeToRestore = _originalTheme;
        var designToRestore = _originalDesign;
        _onClose();

        // Apply theme AFTER dialog is fully closed to override any binding-triggered changes
        Dispatcher.UIThread.Post(() =>
        {
            App.Instance?.ApplyTheme(themeToRestore, designToRestore);
        }, DispatcherPriority.Background);
    }

    [RelayCommand]
    private void ResetToDefaults()
    {
        ConfirmBeforeDelete = true;
        ConfirmBeforePurge = true;
        AutoRefreshMessages = false;
        AutoRefreshIntervalSeconds = 30;
        DefaultMessageCount = 100;
        MessagesPerPage = 100;
        ShowDeadLetterBadges = true;
        ShowTopicActionButtons = true;
        EnableMessagePreview = true;
        Theme = "Light";
        Design = AppThemes.ClassicDesign;
        RestoreTabsOnStartup = true;
        EnableTelemetry = false;
        AutoCheckForUpdates = true;
        McpSettings.ResetToDefaults();
    }

    [RelayCommand]
    private async Task CheckForUpdatesNowAsync()
    {
        if (_updateService == null || IsCheckingForUpdates)
            return;

        try
        {
            IsCheckingForUpdates = true;
            await _updateService.CheckForUpdatesAsync(manualCheck: true);
            RefreshUpdateStatus();
        }
        finally
        {
            IsCheckingForUpdates = false;
            RefreshUpdateStatus();
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (_updateService == null || !CanInstallUpdate)
            return;

        string? installErrorMessage = null;

        try
        {
            IsInstallingUpdate = true;

            if (_updateService.Status == UpdateStatus.UpdateAvailable)
            {
                await _updateService.DownloadUpdateAsync();
                return;
            }

            if (_updateService.Status == UpdateStatus.ReadyToRestart)
            {
                await _updateService.InstallUpdateAsync();
            }
        }
        catch (Exception ex)
        {
            installErrorMessage = $"Update install failed: {ex.Message}";
            UpdateStatusMessage = installErrorMessage;
        }
        finally
        {
            IsInstallingUpdate = false;
            RefreshUpdateStatus();
            if (installErrorMessage != null)
            {
                UpdateStatusMessage = installErrorMessage;
            }
        }
    }

    [RelayCommand]
    private void ViewReleaseNotes()
    {
        _onClose();
        _mainViewModel?.ShowWhatsNewCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenUpdateReleases()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "https://github.com/soliktomasz/BusLane/releases",
            UseShellExecute = true
        };

        try
        {
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            UpdateStatusMessage = $"Failed to open releases: {ex.Message}";
        }
    }

    private void RefreshUpdateStatus()
    {
        CanSelfUpdate = _updateService?.CanSelfUpdate ?? false;
        UpdateStatusMessage = _updateService?.StatusMessage ?? "Update service is unavailable.";
        OnPropertyChanged(nameof(ShowUpdateInstallAction));
        OnPropertyChanged(nameof(CanInstallUpdate));
        OnPropertyChanged(nameof(UpdateInstallActionText));
        OnPropertyChanged(nameof(CanCheckForUpdates));
    }

    private void OnUpdateStatusChanged(object? sender, UpdateStatus status)
    {
        Dispatcher.UIThread.Post(RefreshUpdateStatus);
    }

    [RelayCommand]
    private async Task ExportDiagnosticBundleAsync()
    {
        if (_diagnosticBundleService == null || IsExportingDiagnosticBundle)
            return;

        try
        {
            IsExportingDiagnosticBundle = true;
            DiagnosticBundleStatus = "Creating diagnostic bundle...";
            var bundlePath = await _diagnosticBundleService.ExportAsync();
            DiagnosticBundleStatus = $"Diagnostic bundle saved to {bundlePath}";
        }
        catch (Exception ex)
        {
            DiagnosticBundleStatus = $"Diagnostic export failed: {ex.Message}";
        }
        finally
        {
            IsExportingDiagnosticBundle = false;
        }
    }

    /// <summary>
    /// Unsubscribes from update service events so closed Settings instances no longer receive status refreshes.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_updateService != null)
        {
            _updateService.StatusChanged -= OnUpdateStatusChanged;
        }
    }
}
