namespace BusLane.Tests.Mcp;

using System.IO.Pipelines;
using System.Text.Json;
using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Models.Security;
using BusLane.Services.Abstractions;
using BusLane.Services.Auth;
using BusLane.Services.Mcp;
using BusLane.Services.Security;
using BusLane.Services.Storage;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NSubstitute;

public class McpProtocolIntegrationTests
{
    [Fact]
    public async Task McpServer_OverStreamTransport_ListsToolsResourcesPromptsAndExecutesCalls()
    {
        // Arrange: wire real McpServer + McpClient over in-memory pipes with mocked storage/auth
        var services = new ServiceCollection();
        McpServerFactory.ConfigureServices(services, new McpRuntimeOptions { DisableDesktopBridge = true });

        var prefs = Substitute.For<IPreferencesService>();
        prefs.McpPermissionMode.Returns(nameof(McpPermissionMode.ReadOnly));
        services.AddSingleton(prefs);

        var appLock = Substitute.For<IAppLockService>();
        appLock.GetSnapshotAsync(Arg.Any<CancellationToken>()).Returns(AppLockSnapshot.Disabled);
        services.AddSingleton(appLock);

        var auth = Substitute.For<IAzureAuthService>();
        auth.TrySilentLoginAsync(Arg.Any<CancellationToken>()).Returns(false);
        services.AddSingleton(auth);

        var connStorage = Substitute.For<IConnectionStorageService>();
        connStorage.GetConnectionsAsync().Returns([
            SavedConnection.Create(
                "staging-orders",
                "Endpoint=sb://staging-orders.servicebus.windows.net/;SharedAccessKeyName=Listen;SharedAccessKey=TOPSECRETKEY==",
                ConnectionType.Namespace,
                environment: ConnectionEnvironment.Test)
        ]);
        services.AddSingleton(connStorage);

        var audit = Substitute.For<IMcpAuditLogService>();
        services.AddSingleton(audit);

        await using var sp = services.BuildServiceProvider();
        var serverOptions = McpServerFactory.CreateServerOptions(sp);

        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        await using var serverTransport = new StreamServerTransport(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            "buslane-test",
            NullLoggerFactory.Instance);

        await using var server = McpServer.Create(serverTransport, serverOptions, NullLoggerFactory.Instance, sp);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = server.RunAsync(cts.Token);

        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance),
            loggerFactory: NullLoggerFactory.Instance,
            cancellationToken: cts.Token);

        // Act 1: List tools, resources, prompts
        var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
        var resources = await client.ListResourcesAsync(cancellationToken: cts.Token);
        var resourceTemplates = await client.ListResourceTemplatesAsync(cancellationToken: cts.Token);
        var prompts = await client.ListPromptsAsync(cancellationToken: cts.Token);

        // Assert 1: Verify full MCP surface is registered
        tools.Select(t => t.Name).Should().Contain([
            "list_connections",
            "get_namespace_overview",
            "peek_messages",
            "search_messages",
            "analyze_dead_letters",
            "send_message",
            "preview_replay_message",
            "receive_locked_messages",
            "export_namespace_topology",
            "purge_or_delete_messages",
            "get_workspace_context",
            "open_in_buslane"
        ]);
        tools.Should().HaveCountGreaterThanOrEqualTo(30);

        resources.Select(r => r.Uri).Should().Contain("buslane://connections");
        resourceTemplates.Select(r => r.UriTemplate).Should().Contain("buslane://connections/{connection}/overview");

        prompts.Select(p => p.Name).Should().Contain([
            "triage_dead_letters",
            "investigate_correlation",
            "namespace_health_check",
            "compare_environments",
            "craft_test_message"
        ]);

        // Act 2: Invoke list_connections over real MCP JSON-RPC protocol
        var callResult = await client.CallToolAsync("list_connections", cancellationToken: cts.Token);
        var text = callResult.Content.OfType<TextContentBlock>().First().Text;

        // Assert 2: Valid JSON, contains connection name, never leaks SharedAccessKey
        using var doc = JsonDocument.Parse(text);
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        text.Should().Contain("staging-orders");
        text.Should().NotContain("TOPSECRETKEY==");

        // Act 3: Invoke a prompt over MCP protocol
        var promptResult = await client.GetPromptAsync(
            "triage_dead_letters",
            new Dictionary<string, object?> { ["connection"] = "staging-orders", ["entityName"] = "orders-q" },
            cancellationToken: cts.Token);
        promptResult.Messages.Should().NotBeEmpty();

        // Clean shutdown
        await cts.CancelAsync();
        try { await serverTask; } catch (OperationCanceledException) { }
    }
}
