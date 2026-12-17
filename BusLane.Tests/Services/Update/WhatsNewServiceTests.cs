namespace BusLane.Tests.Services.Update;

using System.Net;
using System.Text;
using BusLane.Models.Update;
using BusLane.Services.Update;
using FluentAssertions;

public class WhatsNewServiceTests
{
    [Theory]
    [InlineData("1.0.1", "1.0.0", true, true)]
    [InlineData("v1.1.0", "1.0.1", true, true)]
    [InlineData("1.0.1", "1.0.1-preview.0", true, true)]
    [InlineData("1.0.1-preview.2", "1.0.1-preview.1", true, true)]
    [InlineData("1.0.1", null, true, true)]
    [InlineData("1.0.1", "", true, true)]
    [InlineData("1.0.1", "1.0.1", true, false)]
    [InlineData("v1.0.1+abc123", "1.0.1", true, false)]
    [InlineData("1.0.0", "1.0.1", true, false)]
    [InlineData("1.0.1-preview.0", "1.0.1", true, false)]
    [InlineData("1.0.1", "1.0.0", false, false)]
    [InlineData("1.0.1", null, false, false)]
    [InlineData("0.0.0", "0.0.0", true, false)]
    [InlineData("0.0.0", null, true, false)]
    [InlineData("", "1.0.0", true, false)]
    public void ShouldShowAfterUpdate_EvaluatesVersionAndOnboardingState(
        string currentVersion,
        string? lastSeenVersion,
        bool hasSeenIntroduction,
        bool expected)
    {
        // Arrange
        using var sut = new WhatsNewService();

        // Act
        var result = sut.ShouldShowAfterUpdate(currentVersion, lastSeenVersion, hasSeenIntroduction);

        // Assert
        result.Should().Be(expected);
    }

    [Fact]
    public async Task GetReleaseNotesAsync_WhenBundledNotesExist_ReturnsBundledWithoutCallingGitHub()
    {
        // Arrange
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("GitHub API should not be called when bundled notes exist"));
        using var httpClient = new HttpClient(handler);
        var bundledJson = """
            {
              "releases": [
                {
                  "version": "2.0.0",
                  "title": "BusLane 2.0",
                  "summary": "Curated release summary.",
                  "highlights": [
                    {
                      "title": "Fast search",
                      "description": "Instant message filtering.",
                      "icon": "Search"
                    }
                  ]
                }
              ]
            }
            """;
        using var sut = new WhatsNewService(httpClient, bundledJson);

        // Act
        var release = await sut.GetReleaseNotesAsync("v2.0.0+deadbeef");

        // Assert
        release.Source.Should().Be(WhatsNewSource.Bundled);
        release.Version.Should().Be("2.0.0");
        release.DisplayVersion.Should().Be("v2.0.0");
        release.Title.Should().Be("BusLane 2.0");
        release.Summary.Should().Be("Curated release summary.");
        release.Highlights.Should().ContainSingle();
        release.Highlights[0].Title.Should().Be("Fast search");
        release.Highlights[0].Icon.Should().Be("Search");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task GetReleaseNotesAsync_DefaultEmbeddedCatalog_LoadsKnownBundledVersion()
    {
        // Arrange
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("GitHub API should not be called for bundled 1.0.1"));
        using var httpClient = new HttpClient(handler);
        using var sut = new WhatsNewService(httpClient);

        // Act
        var release = await sut.GetReleaseNotesAsync("1.0.1");

        // Assert
        release.Source.Should().Be(WhatsNewSource.Bundled);
        release.Version.Should().Be("1.0.1");
        release.Highlights.Should().NotBeEmpty();
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task GetReleaseNotesAsync_WhenNotBundled_FetchesAndParsesGitHubReleaseNotesAndCachesResult()
    {
        // Arrange
        var gitHubResponseJson = """
            {
              "name": "v2.5.0",
              "html_url": "https://github.com/soliktomasz/BusLane/releases/tag/v2.5.0",
              "published_at": "2026-12-20T12:00:00Z",
              "body": "## What's Changed\n* **Added** [What's New](https://example.com) dialog by @dev\n- Fixed `counter` refresh\n\n### Bug Fixes\n- Resolved startup race condition\n\n**Full Changelog**: https://github.com/soliktomasz/BusLane/compare/v2.4.0...v2.5.0"
            }
            """;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            request.RequestUri!.ToString().Should().Be("https://api.github.com/repos/soliktomasz/BusLane/releases/tags/v2.5.0");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(gitHubResponseJson, Encoding.UTF8, "application/json")
            });
        });
        using var httpClient = new HttpClient(handler);
        using var sut = new WhatsNewService(httpClient, """{"releases":[]}""");

        // Act
        var first = await sut.GetReleaseNotesAsync("2.5.0");
        var second = await sut.GetReleaseNotesAsync("2.5.0");

        // Assert
        first.Source.Should().Be(WhatsNewSource.GitHub);
        first.Version.Should().Be("2.5.0");
        first.Title.Should().Be("v2.5.0");
        first.ReleaseUrl.Should().Be("https://github.com/soliktomasz/BusLane/releases/tag/v2.5.0");
        first.PublishedAt.Should().NotBeNull();
        first.Sections.Should().HaveCount(2);
        first.Sections[0].Heading.Should().Be("What's Changed");
        first.Sections[0].Items.Should().Equal(
            "Added What's New dialog by @dev",
            "Fixed counter refresh");
        first.Sections[1].Heading.Should().Be("Bug Fixes");
        first.Sections[1].Items.Should().Equal("Resolved startup race condition");
        second.Should().BeSameAs(first);
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetReleaseNotesAsync_WhenGitHubFails_ReturnsFallbackReleaseWithoutThrowing()
    {
        // Arrange
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var httpClient = new HttpClient(handler);
        using var sut = new WhatsNewService(httpClient, """{"releases":[]}""");

        // Act
        var release = await sut.GetReleaseNotesAsync("9.9.9");

        // Assert
        release.Source.Should().Be(WhatsNewSource.Fallback);
        release.Version.Should().Be("9.9.9");
        release.ReleaseUrl.Should().Be("https://github.com/soliktomasz/BusLane/releases/tag/v9.9.9");
        release.Summary.Should().Contain("v9.9.9");
        release.Highlights.Should().BeEmpty();
        release.Sections.Should().BeEmpty();
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public int CallCount { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return _handler(request, cancellationToken);
        }
    }
}
