namespace BusLane.Services.Update;

using BusLane.Models.Update;

/// <summary>
/// Resolves post-update visibility and release notes for the What's New dialog.
/// </summary>
public interface IWhatsNewService
{
    /// <summary>
    /// Determines whether the What's New dialog should be displayed automatically after an update.
    /// </summary>
    bool ShouldShowAfterUpdate(string currentVersion, string? lastSeenVersion, bool hasSeenIntroduction);

    /// <summary>
    /// Loads release notes for the specified version using bundled notes first, then GitHub Releases, then a fallback.
    /// </summary>
    Task<WhatsNewRelease> GetReleaseNotesAsync(string version, CancellationToken ct = default);
}
