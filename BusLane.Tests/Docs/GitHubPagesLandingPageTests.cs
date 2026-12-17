namespace BusLane.Tests.Docs;

using System.IO;
using System.Text.RegularExpressions;
using FluentAssertions;

/// <summary>
/// Verifies the published GitHub Pages landing page remains accessible, local, and product-focused.
/// </summary>
public partial class GitHubPagesLandingPageTests
{
    /// <summary>Verifies the hero presents the approved product-led message.</summary>
    [Fact]
    public void LandingPage_ApprovedHero_UsesProductLedMessage()
    {
        // Arrange
        var html = ReadLandingPage();

        // Act
        var heading = HeadingRegex().Match(html);

        // Assert
        heading.Success.Should().BeTrue("the landing page should expose one primary heading");
        NormalizeText(heading.Groups[1].Value).Should().Be("Know what’s happening in your Service Bus.");
    }

    /// <summary>Verifies the page respects the reduced-motion preference.</summary>
    [Fact]
    public void LandingPage_DisplayPreferences_ProvideReducedMotionMode()
    {
        // Arrange
        var css = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "docs", "assets", "site.css"));

        // Act
        var supportsReducedMotion = css.Contains("prefers-reduced-motion: reduce", StringComparison.Ordinal);

        // Assert
        supportsReducedMotion.Should().BeTrue("the page should avoid forced motion");
    }

    /// <summary>Verifies the screenshot gallery uses accessible view buttons and local image assets.</summary>
    [Fact]
    public void LandingPage_ScreenshotGallery_UsesAccessibleLocalViews()
    {
        // Arrange
        var repositoryRoot = FindRepositoryRoot();
        var html = ReadLandingPage();

        // Act
        var views = GalleryViewRegex().Matches(html);
        var localImages = LocalImageRegex().Matches(html).Select(match => match.Groups[1].Value).Distinct();

        // Assert
        views.Should().HaveCount(4);
        views.Count(match => match.Value.Contains("aria-pressed=\"true\"", StringComparison.Ordinal)).Should().Be(1);
        views.Should().OnlyContain(match => html.Contains($"id=\"{match.Groups[1].Value}\""), "every button should control an existing screenshot");
        localImages.Should().OnlyContain(
            path => File.Exists(Path.Combine(repositoryRoot, "docs", path)),
            "every rendered image should ship inside the GitHub Pages artifact");
    }

    /// <summary>Verifies visible landing-page copy contains no banned dash characters.</summary>
    [Fact]
    public void LandingPage_VisibleCopy_ContainsNoBannedDashCharacters()
    {
        // Arrange
        var html = ReadLandingPage();

        // Act
        var withoutCode = ScriptAndStyleRegex().Replace(html, string.Empty);
        var visibleCopy = HtmlTagRegex().Replace(withoutCode, " ");

        // Assert
        visibleCopy.Should().NotContain("—");
        visibleCopy.Should().NotContain("–");
    }

    /// <summary>Verifies production markup has no dependency on remote fonts or scripts.</summary>
    [Fact]
    public void LandingPage_ProductionMarkup_RequiresNoRemoteFontOrScript()
    {
        // Arrange
        var html = ReadLandingPage();

        // Act
        var hasRemoteFont = RemoteFontRegex().IsMatch(html);
        var hasRemoteScript = RemoteScriptRegex().IsMatch(html);

        // Assert
        hasRemoteFont.Should().BeFalse("the page should use its system font stack without a blocking font request");
        hasRemoteScript.Should().BeFalse("the static page should not depend on third-party JavaScript");
    }

    private static string ReadLandingPage()
    {
        var path = Path.Combine(FindRepositoryRoot(), "docs", "index.html");
        File.Exists(path).Should().BeTrue($"expected GitHub Pages entry point '{path}' to exist");
        return File.ReadAllText(path);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BusLane.sln")))
        {
            directory = directory.Parent;
        }

        directory.Should().NotBeNull("the test must run from within the BusLane repository");
        return directory!.FullName;
    }

    private static string NormalizeText(string value)
    {
        var withoutTags = HtmlTagRegex().Replace(value, " ");
        return WhitespaceRegex().Replace(withoutTags, " ").Trim();
    }

    [GeneratedRegex("<h1[^>]*>(.*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex("<button[^>]*aria-pressed=\"(?:true|false)\"[^>]*aria-controls=\"([^\"]+)\"[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex GalleryViewRegex();

    [GeneratedRegex("(?:src|data-image)=\"(?!https?://|data:|#)([^\"]+\\.(?:png|jpe?g|webp))\"", RegexOptions.IgnoreCase)]
    private static partial Regex LocalImageRegex();

    [GeneratedRegex("<(?:script|style)[^>]*>.*?</(?:script|style)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptAndStyleRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("\\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"(?:fonts\.(?:googleapis|gstatic)\.com|fonts\.bunny\.net)", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteFontRegex();

    [GeneratedRegex("""<script\b[^>]*\bsrc\s*=\s*["'](?:https?:)?//""", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteScriptRegex();
}
