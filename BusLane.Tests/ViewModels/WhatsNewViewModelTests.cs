namespace BusLane.Tests.ViewModels;

using BusLane.Models.Update;
using BusLane.Services.Update;
using BusLane.ViewModels;
using FluentAssertions;
using NSubstitute;

public class WhatsNewViewModelTests
{
    [Fact]
    public async Task ShowAsync_WithBundledRelease_OpensDialogAndPopulatesHighlights()
    {
        // Arrange
        var service = Substitute.For<IWhatsNewService>();
        service.GetReleaseNotesAsync("1.0.1", Arg.Any<CancellationToken>())
            .Returns(new WhatsNewRelease
            {
                Version = "1.0.1",
                Title = "What's New in BusLane",
                Summary = "Fresh entity counters and updates.",
                PublishedAt = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero),
                ReleaseUrl = "https://github.com/soliktomasz/BusLane/releases/tag/v1.0.1",
                Highlights =
                [
                    new WhatsNewHighlight("Live counters", "Counters refresh automatically.", "RefreshCw")
                ],
                Source = WhatsNewSource.Bundled
            });
        using var sut = new WhatsNewViewModel(service);

        // Act
        await sut.ShowAsync("1.0.1");

        // Assert
        sut.IsOpen.Should().BeTrue();
        sut.IsLoading.Should().BeFalse();
        sut.VersionBadge.Should().Be("v1.0.1");
        sut.Title.Should().Be("What's New in BusLane");
        sut.Summary.Should().Be("Fresh entity counters and updates.");
        sut.PublishedDateText.Should().StartWith("Released ");
        sut.HasHighlights.Should().BeTrue();
        sut.HasSections.Should().BeFalse();
        sut.IsFallback.Should().BeFalse();
        sut.Highlights.Should().ContainSingle(h => h.Title == "Live counters");
    }

    [Fact]
    public async Task ShowAsync_WithFallbackRelease_SetsFallbackFlag()
    {
        // Arrange
        var service = Substitute.For<IWhatsNewService>();
        service.GetReleaseNotesAsync("2.0.0", Arg.Any<CancellationToken>())
            .Returns(new WhatsNewRelease
            {
                Version = "2.0.0",
                Title = "BusLane v2.0.0",
                Summary = "Updated to v2.0.0.",
                ReleaseUrl = "https://github.com/soliktomasz/BusLane/releases/tag/v2.0.0",
                Source = WhatsNewSource.Fallback
            });
        using var sut = new WhatsNewViewModel(service);

        // Act
        await sut.ShowAsync("2.0.0");

        // Assert
        sut.IsOpen.Should().BeTrue();
        sut.IsFallback.Should().BeTrue();
        sut.HasHighlights.Should().BeFalse();
        sut.HasSections.Should().BeFalse();
    }

    [Fact]
    public async Task CloseCommand_WhenOpen_ClosesDialogAndInvokesCallback()
    {
        // Arrange
        var closedCount = 0;
        var service = Substitute.For<IWhatsNewService>();
        service.GetReleaseNotesAsync("1.0.1", Arg.Any<CancellationToken>())
            .Returns(new WhatsNewRelease { Version = "1.0.1", Source = WhatsNewSource.Fallback });
        using var sut = new WhatsNewViewModel(service, onClosed: () => closedCount++);
        await sut.ShowAsync("1.0.1");

        // Act
        sut.CloseCommand.Execute(null);

        // Assert
        sut.IsOpen.Should().BeFalse();
        closedCount.Should().Be(1);
    }

    [Fact]
    public async Task OpenReleaseNotesInBrowserCommand_WithHttpsUrl_InvokesLauncher()
    {
        // Arrange
        string? openedUrl = null;
        var service = Substitute.For<IWhatsNewService>();
        service.GetReleaseNotesAsync("1.0.1", Arg.Any<CancellationToken>())
            .Returns(new WhatsNewRelease
            {
                Version = "1.0.1",
                ReleaseUrl = "https://github.com/soliktomasz/BusLane/releases/tag/v1.0.1",
                Source = WhatsNewSource.Bundled
            });
        using var sut = new WhatsNewViewModel(service, openUrl: url => openedUrl = url);
        await sut.ShowAsync("1.0.1");

        // Act
        sut.OpenReleaseNotesInBrowserCommand.Execute(null);

        // Assert
        openedUrl.Should().Be("https://github.com/soliktomasz/BusLane/releases/tag/v1.0.1");
    }

    [Fact]
    public void OpenReleaseNotesInBrowserCommand_WithNonHttpsUrl_DoesNotInvokeLauncher()
    {
        // Arrange
        string? openedUrl = null;
        var service = Substitute.For<IWhatsNewService>();
        using var sut = new WhatsNewViewModel(service, openUrl: url => openedUrl = url)
        {
            ReleaseUrl = "file:///etc/passwd"
        };

        // Act
        sut.OpenReleaseNotesInBrowserCommand.Execute(null);

        // Assert
        openedUrl.Should().BeNull();
    }
}
