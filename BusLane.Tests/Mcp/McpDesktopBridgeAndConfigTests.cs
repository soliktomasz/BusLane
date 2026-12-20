namespace BusLane.Tests.Mcp;

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Logging;
using BusLane.Models.Mcp;
using BusLane.Services.Abstractions;
using BusLane.Services.Infrastructure;
using BusLane.Services.Mcp;
using BusLane.ViewModels;
using FluentAssertions;
using NSubstitute;

public class McpDesktopBridgeAndConfigTests
{
    [Theory]
    [InlineData(McpClientTarget.ClaudeDesktop, "mcpServers")]
    [InlineData(McpClientTarget.ClaudeCode, "claude mcp add buslane")]
    [InlineData(McpClientTarget.VsCode, "\"servers\"")]
    [InlineData(McpClientTarget.Cursor, "mcpServers")]
    [InlineData(McpClientTarget.Antigravity, "mcpServers")]
    [InlineData(McpClientTarget.Codex, "[mcp_servers.buslane]")]
    public void ClientConfigGenerator_GeneratesValidSnippetsForAllClients(McpClientTarget target, string expectedMarker)
    {
        // Act
        var snippet = McpClientConfigGenerator.GenerateSnippet(target, "/opt/buslane/buslane-mcp", readOnlyFlag: true);

        // Assert
        snippet.Should().Contain(expectedMarker);
        snippet.Should().Contain("/opt/buslane/buslane-mcp");
        snippet.Should().Contain("--read-only");
    }

    [Fact]
    public async Task DesktopBridgeService_EnforcesBearerAuthAndOriginAndServesWorkspaceRoundTrip()
    {
        // Arrange
        var runtimePath = Path.Combine(Path.GetTempPath(), $"buslane-mcp-runtime-{Guid.NewGuid():N}.json");
        var version = Substitute.For<IVersionService>();
        version.InformationalVersion.Returns("1.1.0");

        var expectedSnapshot = new McpWorkspaceSnapshot(
            IsAppLocked: false,
            IsAzureAuthenticated: true,
            AzureUserName: "dev@example.com",
            ActiveTabId: "tab-1",
            Tabs: [
                new McpWorkspaceTabSnapshot(
                    "tab-1", "orders-dev", ConnectionMode.ConnectionString, true, true,
                    "conn-1", "orders-dev", "orders-dev.servicebus.windows.net", ConnectionEnvironment.Development,
                    null, "orders-q", null, true, null, 42, "msg-42")
            ],
            CorrelationGroupCount: 3);

        using var bridgeService = new McpDesktopBridgeService(version, runtimePath);
        bridgeService.Start(
            () => Task.FromResult(expectedSnapshot),
            () => [],
            req => Task.FromResult(new McpNavigationResult(true, $"Navigated to {req.EntityName}", "tab-1", req.EntityName)));

        try
        {
            bridgeService.IsRunning.Should().BeTrue();
            bridgeService.ActivePort.Should().NotBeNull();
            File.Exists(runtimePath).Should().BeTrue();

            using var rawHttp = new HttpClient();
            var baseUrl = $"http://127.0.0.1:{bridgeService.ActivePort!.Value}";

            // Unauthorized request rejected with 401
            var unauth = await rawHttp.GetAsync($"{baseUrl}/api/workspace");
            unauth.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // Non-loopback Origin rejected with 403 (DNS rebinding protection)
            var runtimeInfo = JsonSerializer.Deserialize<McpRuntimeInfo>(
                await File.ReadAllTextAsync(runtimePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

            using var evilReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/workspace");
            evilReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runtimeInfo.Token);
            evilReq.Headers.Add("Origin", "https://evil.example.com");
            var evilResp = await rawHttp.SendAsync(evilReq);
            evilResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // Real DesktopBridgeClient round-trip succeeds
            using var client = new DesktopBridgeClient(new McpRuntimeOptions(), runtimePath);
            var workspace = await client.TryGetWorkspaceAsync();
            workspace.Should().NotBeNull();
            workspace!.ActiveTabId.Should().Be("tab-1");
            workspace.Tabs.Should().ContainSingle(t => t.SelectedEntityName == "orders-q" && t.ShowDeadLetter);

            var nav = await client.TryNavigateAsync(new McpNavigationRequest(EntityName: "orders-q", ShowDeadLetter: true));
            nav.Should().NotBeNull();
            nav!.Navigated.Should().BeTrue();
        }
        finally
        {
            bridgeService.Stop();
        }

        // Stopping bridge cleans up discovery file
        File.Exists(runtimePath).Should().BeFalse();
    }

    [Fact]
    public async Task McpSettingsViewModel_LoadsSavesResetsAndImportsAuditIntoLogSink()
    {
        // Arrange
        var prefs = Substitute.For<IPreferencesService>();
        prefs.McpPermissionMode.Returns(nameof(McpPermissionMode.Standard));
        prefs.McpAllowProductionWrites.Returns(true);
        prefs.McpEnableDesktopBridge.Returns(true);

        var audit = Substitute.For<IMcpAuditLogService>();
        audit.ReadRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([
            new McpAuditEntry(DateTimeOffset.UtcNow, "peek_messages", "Success", 21, McpPermissionMode.Standard, "orders-dev")
        ]);

        var logSink = Substitute.For<ILogSink>();
        var sut = new McpSettingsViewModel(prefs, null, null, audit, logSink);

        // Assert loaded state
        sut.PermissionMode.Should().Be(nameof(McpPermissionMode.Standard));
        sut.AllowProductionWrites.Should().BeTrue();
        sut.EnableDesktopBridge.Should().BeTrue();

        // Act: load audit entries into log sink
        await sut.LoadAuditIntoLogViewerCommand.ExecuteAsync(null);
        logSink.Received(1).Log(Arg.Is<LogEntry>(e => e.Source == LogSource.Mcp && e.Message.Contains("peek_messages")));

        // Act: reset to safe defaults and save
        sut.ResetToDefaults();
        sut.SaveToPreferences();
        prefs.Received().McpPermissionMode = nameof(McpPermissionMode.ReadOnly);
        prefs.Received().McpAllowProductionWrites = false;
        prefs.Received().McpEnableDesktopBridge = false;
    }
}
