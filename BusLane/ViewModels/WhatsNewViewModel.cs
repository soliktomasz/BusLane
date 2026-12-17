namespace BusLane.ViewModels;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using BusLane.Models.Update;
using BusLane.Services.Update;
using BusLane.ViewModels.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

/// <summary>
/// Manages state and loading for the post-update What's New dialog.
/// </summary>
public partial class WhatsNewViewModel : ViewModelBase, IDisposable
{
    private const string DefaultReleaseUrl = "https://github.com/soliktomasz/BusLane/releases";

    private readonly IWhatsNewService _whatsNewService;
    private readonly Action? _onClosed;
    private readonly Action<string> _openUrl;
    private CancellationTokenSource? _loadCts;
    private bool _disposed;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _versionBadge = string.Empty;
    [ObservableProperty] private string _title = "What's New in BusLane";
    [ObservableProperty] private string _summary = string.Empty;
    [ObservableProperty] private string? _publishedDateText;
    [ObservableProperty] private string _releaseUrl = DefaultReleaseUrl;
    [ObservableProperty] private bool _isFallback;
    [ObservableProperty] private bool _hasHighlights;
    [ObservableProperty] private bool _hasSections;

    public ObservableCollection<WhatsNewHighlight> Highlights { get; } = [];
    public ObservableCollection<WhatsNewSection> Sections { get; } = [];

    public WhatsNewViewModel(
        IWhatsNewService whatsNewService,
        Action? onClosed = null,
        Action<string>? openUrl = null)
    {
        _whatsNewService = whatsNewService;
        _onClosed = onClosed;
        _openUrl = openUrl ?? OpenUrlInBrowser;
    }

    public async Task ShowAsync(string version, CancellationToken ct = default)
    {
        CancelPendingLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loadCts = cts;

        var normalizedVersion = WhatsNewService.NormalizeVersion(version);
        var hasVersion = !string.IsNullOrEmpty(normalizedVersion) && normalizedVersion != "0.0.0";

        IsOpen = true;
        IsLoading = true;
        IsFallback = false;
        HasHighlights = false;
        HasSections = false;
        Highlights.Clear();
        Sections.Clear();
        VersionBadge = hasVersion ? $"v{normalizedVersion}" : string.Empty;
        Title = "What's New in BusLane";
        Summary = "Loading release notes...";
        PublishedDateText = null;
        ReleaseUrl = hasVersion
            ? $"{DefaultReleaseUrl}/tag/v{Uri.EscapeDataString(normalizedVersion)}"
            : DefaultReleaseUrl;

        try
        {
            var release = await _whatsNewService.GetReleaseNotesAsync(version, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
            {
                return;
            }

            ApplyRelease(release);
        }
        catch (OperationCanceledException)
        {
            // Superseded or closed while loading
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load What's New release notes for {Version}", version);
            if (!cts.IsCancellationRequested && ReferenceEquals(_loadCts, cts))
            {
                ApplyFallback(normalizedVersion);
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    [RelayCommand]
    private void Close()
    {
        CancelPendingLoad();
        IsLoading = false;
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        _onClosed?.Invoke();
    }

    [RelayCommand]
    private void OpenReleaseNotesInBrowser()
    {
        if (!Uri.TryCreate(ReleaseUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            _openUrl(ReleaseUrl);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to open release notes URL {Url}", ReleaseUrl);
        }
    }

    private void ApplyRelease(WhatsNewRelease release)
    {
        VersionBadge = release.DisplayVersion;
        Title = string.IsNullOrWhiteSpace(release.Title) ? "What's New in BusLane" : release.Title;
        Summary = release.Summary;
        PublishedDateText = release.PublishedAt.HasValue
            ? $"Released {release.PublishedAt.Value.ToLocalTime().ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}"
            : null;
        ReleaseUrl = string.IsNullOrWhiteSpace(release.ReleaseUrl) ? DefaultReleaseUrl : release.ReleaseUrl;

        Highlights.Clear();
        foreach (var highlight in release.Highlights)
        {
            Highlights.Add(highlight);
        }

        Sections.Clear();
        foreach (var section in release.Sections)
        {
            Sections.Add(section);
        }

        HasHighlights = Highlights.Count > 0;
        HasSections = Sections.Count > 0;
        IsFallback = release.Source == WhatsNewSource.Fallback || (!HasHighlights && !HasSections);
    }

    private void ApplyFallback(string normalizedVersion)
    {
        var hasVersion = !string.IsNullOrEmpty(normalizedVersion) && normalizedVersion != "0.0.0";
        VersionBadge = hasVersion ? $"v{normalizedVersion}" : string.Empty;
        Title = "What's New in BusLane";
        Summary = hasVersion
            ? $"BusLane has been updated to v{normalizedVersion}. Open GitHub Releases to view the full changelog."
            : "Open GitHub Releases to view the latest changelog and release history.";
        PublishedDateText = null;
        ReleaseUrl = hasVersion
            ? $"{DefaultReleaseUrl}/tag/v{Uri.EscapeDataString(normalizedVersion)}"
            : DefaultReleaseUrl;
        Highlights.Clear();
        Sections.Clear();
        HasHighlights = false;
        HasSections = false;
        IsFallback = true;
    }

    private void CancelPendingLoad()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    private static void OpenUrlInBrowser(string url)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingLoad();
    }
}
