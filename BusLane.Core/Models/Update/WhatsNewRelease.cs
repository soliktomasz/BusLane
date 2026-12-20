namespace BusLane.Models.Update;

/// <summary>Indicates where What's New release notes were loaded from.</summary>
public enum WhatsNewSource
{
    Bundled,
    GitHub,
    Fallback
}

/// <summary>A curated highlight item displayed in the What's New modal.</summary>
public sealed record WhatsNewHighlight(
    string Title,
    string Description,
    string Icon = "Sparkles");

/// <summary>A grouped list of release note items (e.g. from GitHub release notes).</summary>
public sealed record WhatsNewSection(
    string Heading,
    IReadOnlyList<string> Items);

/// <summary>Release notes payload shown in the What's New dialog.</summary>
public sealed record WhatsNewRelease
{
    public string Version { get; init; } = string.Empty;
    public string DisplayVersion => string.IsNullOrWhiteSpace(Version) ? string.Empty : $"v{Version}";
    public string Title { get; init; } = "What's New in BusLane";
    public string Summary { get; init; } = string.Empty;
    public DateTimeOffset? PublishedAt { get; init; }
    public string ReleaseUrl { get; init; } = "https://github.com/soliktomasz/BusLane/releases";
    public IReadOnlyList<WhatsNewHighlight> Highlights { get; init; } = [];
    public IReadOnlyList<WhatsNewSection> Sections { get; init; } = [];
    public WhatsNewSource Source { get; init; } = WhatsNewSource.Fallback;
}
