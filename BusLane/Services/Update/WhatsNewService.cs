namespace BusLane.Services.Update;

using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BusLane.Models.Update;
using Serilog;

/// <summary>
/// Resolves post-update release notes from bundled curated notes first,
/// falling back to the GitHub Releases API and finally a built-in fallback summary.
/// </summary>
public sealed partial class WhatsNewService : IWhatsNewService, IDisposable
{
    private const string ReleasesBaseUrl = "https://github.com/soliktomasz/BusLane/releases";
    private const string GitHubReleaseByTagUrlFormat = "https://api.github.com/repos/soliktomasz/BusLane/releases/tags/v{0}";
    private const string EmbeddedResourceSuffix = "whats-new.json";
    private static readonly TimeSpan GitHubRequestTimeout = TimeSpan.FromSeconds(6);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Lazy<IReadOnlyDictionary<string, WhatsNewRelease>> _bundledReleases;
    private readonly ConcurrentDictionary<string, WhatsNewRelease> _cache = new(StringComparer.OrdinalIgnoreCase);

    public WhatsNewService(HttpClient? httpClient = null, string? bundledNotesJson = null)
    {
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = GitHubRequestTimeout };
            _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("BusLane", "1.0"));
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            _ownsHttpClient = true;
        }

        _bundledReleases = new Lazy<IReadOnlyDictionary<string, WhatsNewRelease>>(
            () => LoadBundledReleases(bundledNotesJson));
    }

    public bool ShouldShowAfterUpdate(string currentVersion, string? lastSeenVersion, bool hasSeenIntroduction)
    {
        if (!hasSeenIntroduction)
        {
            return false;
        }

        var normalizedCurrent = NormalizeVersion(currentVersion);
        if (string.IsNullOrEmpty(normalizedCurrent) || normalizedCurrent == "0.0.0")
        {
            return false;
        }

        var normalizedLastSeen = NormalizeVersion(lastSeenVersion);
        if (string.IsNullOrEmpty(normalizedLastSeen))
        {
            return true;
        }

        if (string.Equals(normalizedCurrent, normalizedLastSeen, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (TryParseSemVer(normalizedCurrent, out var currentSemVer) &&
            TryParseSemVer(normalizedLastSeen, out var lastSeenSemVer))
        {
            return CompareSemVer(currentSemVer, lastSeenSemVer) > 0;
        }

        return true;
    }

    public async Task<WhatsNewRelease> GetReleaseNotesAsync(string version, CancellationToken ct = default)
    {
        var normalized = NormalizeVersion(version);
        if (string.IsNullOrEmpty(normalized))
        {
            return CreateFallbackRelease(string.Empty);
        }

        if (_cache.TryGetValue(normalized, out var cached))
        {
            return cached;
        }

        if (_bundledReleases.Value.TryGetValue(normalized, out var bundled))
        {
            _cache[normalized] = bundled;
            return bundled;
        }

        if (normalized != "0.0.0")
        {
            var githubRelease = await TryFetchFromGitHubAsync(normalized, ct);
            if (githubRelease != null)
            {
                _cache[normalized] = githubRelease;
                return githubRelease;
            }
        }

        return CreateFallbackRelease(normalized);
    }

    internal static string NormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return string.Empty;
        }

        var trimmed = version.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        return trimmed.Trim();
    }

    internal static IReadOnlyList<WhatsNewSection> ParseMarkdownSections(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return [];
        }

        var sections = new List<(string Heading, List<string> Items)>();
        string currentHeading = "What's Changed";
        List<string>? currentItems = null;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            // Skip GitHub auto-generated Full Changelog footer line since we provide a direct button
            if (line.StartsWith("**Full Changelog**", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Full Changelog:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var headingMatch = HeadingRegex().Match(line);
            if (headingMatch.Success)
            {
                var headingText = CleanInlineMarkdown(headingMatch.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(headingText))
                {
                    currentHeading = headingText;
                    currentItems = null;
                }
                continue;
            }

            var bulletMatch = BulletRegex().Match(line);
            var itemText = bulletMatch.Success
                ? CleanInlineMarkdown(bulletMatch.Groups[1].Value)
                : CleanInlineMarkdown(line);

            if (string.IsNullOrWhiteSpace(itemText))
            {
                continue;
            }

            if (currentItems == null)
            {
                currentItems = [];
                sections.Add((currentHeading, currentItems));
            }

            currentItems.Add(itemText);
        }

        return sections
            .Where(s => s.Items.Count > 0)
            .Select(s => new WhatsNewSection(s.Heading, s.Items))
            .ToList();
    }

    private async Task<WhatsNewRelease?> TryFetchFromGitHubAsync(string normalizedVersion, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(GitHubRequestTimeout);

            var requestUri = string.Format(GitHubReleaseByTagUrlFormat, Uri.EscapeDataString(normalizedVersion));
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
            {
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("BusLane", "1.0"));
            }

            if (_httpClient.DefaultRequestHeaders.Accept.Count == 0)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            }

            using var response = await _httpClient.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                Log.Debug("GitHub release notes lookup for v{Version} returned {StatusCode}",
                    normalizedVersion, (int)response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var dto = JsonSerializer.Deserialize<GitHubReleaseDto>(json, JsonOptions);
            if (dto == null)
            {
                return null;
            }

            var sections = ParseMarkdownSections(dto.Body);
            if (sections.Count == 0 && string.IsNullOrWhiteSpace(dto.Name))
            {
                return null;
            }

            var releaseUrl = IsHttpsUrl(dto.HtmlUrl)
                ? dto.HtmlUrl!
                : BuildTagReleaseUrl(normalizedVersion);

            var title = !string.IsNullOrWhiteSpace(dto.Name)
                ? dto.Name.Trim()
                : $"What's New in BusLane v{normalizedVersion}";

            return new WhatsNewRelease
            {
                Version = normalizedVersion,
                Title = title,
                Summary = sections.Count > 0
                    ? $"Release notes for BusLane v{normalizedVersion}."
                    : $"BusLane has been updated to v{normalizedVersion}.",
                PublishedAt = dto.PublishedAt,
                ReleaseUrl = releaseUrl,
                Sections = sections,
                Source = WhatsNewSource.GitHub
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to fetch GitHub release notes for v{Version}", normalizedVersion);
            return null;
        }
    }

    private static IReadOnlyDictionary<string, WhatsNewRelease> LoadBundledReleases(string? bundledNotesJson)
    {
        var result = new Dictionary<string, WhatsNewRelease>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var json = bundledNotesJson ?? ReadEmbeddedReleaseNotesJson();
            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }

            var catalog = JsonSerializer.Deserialize<BundledCatalogDto>(json, JsonOptions);
            if (catalog?.Releases == null)
            {
                return result;
            }

            foreach (var entry in catalog.Releases)
            {
                var version = NormalizeVersion(entry.Version);
                if (string.IsNullOrEmpty(version))
                {
                    continue;
                }

                var highlights = (entry.Highlights ?? [])
                    .Where(h => !string.IsNullOrWhiteSpace(h.Title))
                    .Select(h => new WhatsNewHighlight(
                        h.Title.Trim(),
                        h.Description?.Trim() ?? string.Empty,
                        string.IsNullOrWhiteSpace(h.Icon) ? "Sparkles" : h.Icon.Trim()))
                    .ToList();

                var sections = (entry.Sections ?? [])
                    .Where(s => !string.IsNullOrWhiteSpace(s.Heading) && s.Items is { Count: > 0 })
                    .Select(s => new WhatsNewSection(
                        s.Heading.Trim(),
                        (s.Items ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToList()))
                    .Where(s => s.Items.Count > 0)
                    .ToList();

                var releaseUrl = IsHttpsUrl(entry.ReleaseUrl)
                    ? entry.ReleaseUrl!
                    : BuildTagReleaseUrl(version);

                result[version] = new WhatsNewRelease
                {
                    Version = version,
                    Title = string.IsNullOrWhiteSpace(entry.Title)
                        ? $"What's New in BusLane v{version}"
                        : entry.Title.Trim(),
                    Summary = entry.Summary?.Trim() ?? string.Empty,
                    PublishedAt = entry.PublishedAt,
                    ReleaseUrl = releaseUrl,
                    Highlights = highlights,
                    Sections = sections,
                    Source = WhatsNewSource.Bundled
                };
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to parse bundled release notes catalog");
        }

        return result;
    }

    private static string? ReadEmbeddedReleaseNotesJson()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith(EmbeddedResourceSuffix, StringComparison.OrdinalIgnoreCase));

        if (resourceName == null)
        {
            return null;
        }

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static WhatsNewRelease CreateFallbackRelease(string normalizedVersion)
    {
        var hasVersion = !string.IsNullOrEmpty(normalizedVersion) && normalizedVersion != "0.0.0";
        return new WhatsNewRelease
        {
            Version = normalizedVersion,
            Title = hasVersion ? $"BusLane v{normalizedVersion}" : "What's New in BusLane",
            Summary = hasVersion
                ? $"BusLane has been updated to v{normalizedVersion}. Open GitHub Releases to view the full changelog."
                : "Open GitHub Releases to view the latest changelog and release history.",
            ReleaseUrl = hasVersion ? BuildTagReleaseUrl(normalizedVersion) : ReleasesBaseUrl,
            Source = WhatsNewSource.Fallback
        };
    }

    private static string BuildTagReleaseUrl(string normalizedVersion) =>
        $"{ReleasesBaseUrl}/tag/v{Uri.EscapeDataString(normalizedVersion)}";

    private static bool IsHttpsUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static string CleanInlineMarkdown(string text)
    {
        var cleaned = MarkdownLinkRegex().Replace(text, "$1");
        cleaned = BoldItalicRegex().Replace(cleaned, "$2");
        cleaned = InlineCodeRegex().Replace(cleaned, "$1");
        cleaned = WhitespaceRegex().Replace(cleaned, " ");
        return cleaned.Trim();
    }

    private readonly record struct SemVer(int Major, int Minor, int Patch, string? PreRelease);

    private static bool TryParseSemVer(string version, out SemVer semVer)
    {
        semVer = default;
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        string core = version;
        string? preRelease = null;
        var dashIndex = version.IndexOf('-');
        if (dashIndex >= 0)
        {
            core = version[..dashIndex];
            preRelease = version[(dashIndex + 1)..];
            if (string.IsNullOrWhiteSpace(preRelease))
            {
                return false;
            }
        }

        var parts = core.Split('.');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        if (!int.TryParse(parts[0], out var major) || major < 0 ||
            !int.TryParse(parts[1], out var minor) || minor < 0)
        {
            return false;
        }

        var patch = 0;
        if (parts.Length == 3 && (!int.TryParse(parts[2], out patch) || patch < 0))
        {
            return false;
        }

        semVer = new SemVer(major, minor, patch, preRelease);
        return true;
    }

    private static int CompareSemVer(SemVer left, SemVer right)
    {
        var result = left.Major.CompareTo(right.Major);
        if (result != 0) return result;

        result = left.Minor.CompareTo(right.Minor);
        if (result != 0) return result;

        result = left.Patch.CompareTo(right.Patch);
        if (result != 0) return result;

        // Stable release has higher precedence than pre-release
        if (left.PreRelease == null && right.PreRelease == null) return 0;
        if (left.PreRelease == null) return 1;
        if (right.PreRelease == null) return -1;

        var leftParts = left.PreRelease.Split('.');
        var rightParts = right.PreRelease.Split('.');
        var minLength = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < minLength; i++)
        {
            var leftIsNum = int.TryParse(leftParts[i], out var leftNum);
            var rightIsNum = int.TryParse(rightParts[i], out var rightNum);

            if (leftIsNum && rightIsNum)
            {
                result = leftNum.CompareTo(rightNum);
            }
            else if (leftIsNum)
            {
                result = -1;
            }
            else if (rightIsNum)
            {
                result = 1;
            }
            else
            {
                result = string.Compare(leftParts[i], rightParts[i], StringComparison.OrdinalIgnoreCase);
            }

            if (result != 0) return result;
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    [GeneratedRegex(@"^#{1,6}\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(?:[-*•]|\d+\.)\s+(.+)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\([^\)]+\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"(\*\*|__)(.+?)\1")]
    private static partial Regex BoldItalicRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    private sealed class BundledCatalogDto
    {
        public List<BundledReleaseDto>? Releases { get; set; }
    }

    private sealed class BundledReleaseDto
    {
        public string? Version { get; set; }
        public string? Title { get; set; }
        public string? Summary { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public string? ReleaseUrl { get; set; }
        public List<BundledHighlightDto>? Highlights { get; set; }
        public List<BundledSectionDto>? Sections { get; set; }
    }

    private sealed class BundledHighlightDto
    {
        public string Title { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string? Icon { get; set; }
    }

    private sealed class BundledSectionDto
    {
        public string Heading { get; set; } = string.Empty;
        public List<string>? Items { get; set; }
    }

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("body")]
        public string? Body { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }
    }
}
