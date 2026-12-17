namespace BusLane.Tests.Views;

using FluentAssertions;

public class MainWindowViewTests
{
    [Fact]
    public void MainWindow_StatusArea_UsesNeutralIcon()
    {
        // Arrange
        var xaml = File.ReadAllText(GetMainWindowPath());

        // Assert
        xaml.Should().Contain("<LucideIcon Kind=\"Info\" Size=\"13\"");
        xaml.Should().Contain("Foreground=\"{DynamicResource SubtleForeground}\"");
    }

    [Fact]
    public void MainWindow_StatusArea_OpensPopupOnClick()
    {
        // Arrange
        var xaml = File.ReadAllText(GetMainWindowPath());

        // Assert
        xaml.Should().Contain("Text=\"{Binding ShellStatusSummary}\"");
        xaml.Should().Contain("Command=\"{Binding ToggleStatusPopupCommand}\"");
        xaml.Should().Contain("TextTrimming=\"CharacterEllipsis\"");
    }

    [Fact]
    public void MainWindow_ContainsIntroductionSplashOverlay()
    {
        // Arrange
        var xaml = File.ReadAllText(GetMainWindowPath());

        // Assert
        xaml.Should().Contain("IsVisible=\"{Binding ShowIntroductionSplash}\"");
        xaml.Should().Contain("Text=\"Welcome to BusLane\"");
        xaml.Should().Contain("Text=\"Press Cmd+K to open the command palette\"");
        xaml.Should().Contain("Command=\"{Binding DismissIntroductionSplashCommand}\"");
    }

    [Fact]
    public void MainWindow_ContainsWhatsNewDialogOverlay()
    {
        // Arrange
        var mainWindowXaml = File.ReadAllText(GetMainWindowPath());
        var settingsXaml = File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "BusLane", "Views", "Dialogs", "SettingsDialog.axaml")));

        // Assert
        mainWindowXaml.Should().Contain("<dialogs:WhatsNewDialog");
        mainWindowXaml.Should().Contain("DataContext=\"{Binding WhatsNew}\"");
        settingsXaml.Should().Contain("SettingsViewModel.ViewReleaseNotesCommand");
    }

    [Fact]
    public void MainWindow_HostsScheduledMessagesFeaturePanel()
    {
        var xaml = File.ReadAllText(GetMainWindowPath());

        xaml.Should().Contain("FeaturePanels.ShowScheduledMessages");
        xaml.Should().Contain("FeaturePanels.ScheduledMessagesViewModel");
        xaml.Should().Contain("CloseScheduledMessagesCommand");
        xaml.Should().Contain("<controls:ScheduledMessagesView");
    }

    [Fact]
    public void MainWindow_NamespaceWorkspace_HostsDashboardContent()
    {
        // Arrange
        var document = System.Xml.Linq.XDocument.Load(GetMainWindowPath());
        var dashboardXaml = File.ReadAllText(GetControlPath("NamespaceDashboardView.axaml"));
        var dashboard = document.Descendants()
            .Single(element => element.Name.LocalName == "NamespaceDashboardView");

        // Assert
        dashboard.Parent.Should().NotBeNull();
        dashboard.Parent!.Attribute("IsVisible")?.Value.Should().Be("{Binding IsNamespaceOverviewVisible}");
        dashboard.Attribute("IsVisible").Should().BeNull();
        dashboard.Attribute("DataContext")?.Value.Should().Be("{Binding NamespaceDashboard}");
        document.ToString().Should().NotContain("FeaturePanels.ShowCharts");
        document.ToString().Should().NotContain("CloseChartsCommand");
        dashboardXaml.Should().Contain("CloseOverviewCommand");
    }

    [Fact]
    public void MainWindow_EntityWorkspace_ShowsBreadcrumbInMessageHeaderWithoutOverviewLink()
    {
        // Arrange
        var xaml = File.ReadAllText(GetControlPath("MessagesPanelView.axaml"));
        var breadcrumbXaml = File.ReadAllText(GetControlPath("NamespaceWorkspaceBreadcrumb.axaml"));

        // Assert
        xaml.Should().Contain("<controls:NamespaceWorkspaceBreadcrumb");
        breadcrumbXaml.Should().NotContain("BackToOverviewCommand");
        breadcrumbXaml.Should().NotContain("Text=\"Overview\"");
        breadcrumbXaml.Should().Contain("{Binding WorkspaceEntityKindLabel}");
        breadcrumbXaml.Should().Contain("{Binding ActiveTab.TabTitle}");
    }

    [Fact]
    public void MainWindow_EntityWorkspaces_OccludeUnderlyingOverview()
    {
        // Removing either background exposes the Overview header beneath the breadcrumb.
        var document = System.Xml.Linq.XDocument.Load(GetMainWindowPath());
        var workspaceBindings = new[]
        {
            "{Binding IsAzureEntityWorkspaceVisible}",
            "{Binding IsConnectionStringEntityWorkspaceVisible}"
        };

        var workspaces = document.Descendants()
            .Where(element => element.Name.LocalName == "Grid")
            .Where(element => workspaceBindings.Contains(element.Attribute("IsVisible")?.Value))
            .ToList();

        workspaces.Should().HaveCount(2);
        workspaces.Should().OnlyContain(element =>
            element.Attribute("Background") != null
            && element.Attribute("Background")!.Value == "{DynamicResource AppBackground}");
    }

    private static string GetMainWindowPath()
    {
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "BusLane",
            "Views",
            "MainWindow.axaml"));
    }

    private static string GetControlPath(string fileName)
    {
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "BusLane",
            "Views",
            "Controls",
            fileName));
    }
}
