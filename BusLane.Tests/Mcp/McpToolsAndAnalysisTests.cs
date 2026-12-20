namespace BusLane.Tests.Mcp;

using System.Text.Json;
using BusLane.Mcp.Infrastructure;
using BusLane.Mcp.Tools;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Models.Security;
using BusLane.Services.Abstractions;
using BusLane.Services.Auth;
using BusLane.Services.Infrastructure;
using BusLane.Services.Mcp;
using BusLane.Services.Monitoring;
using BusLane.Services.Security;
using BusLane.Services.ServiceBus;
using BusLane.Services.Storage;
using FluentAssertions;
using NSubstitute;

public class McpToolsAndAnalysisTests
{
    private static (
        IMcpConnectionResolver Resolver,
        IMcpPolicyGuard Policy,
        IMcpConfirmationTokenService Tokens,
        IServiceBusOperations Operations,
        McpToolExecutionContext Exec) CreateTestHarness(
            McpPermissionMode mode = McpPermissionMode.ReadOnly,
            ConnectionEnvironment env = ConnectionEnvironment.Development,
            bool allowProductionWrites = false)
    {
        var prefs = Substitute.For<IPreferencesService>();
        prefs.McpPermissionMode.Returns(mode.ToString());
        prefs.McpAllowProductionWrites.Returns(allowProductionWrites);

        var appLock = Substitute.For<IAppLockService>();
        appLock.GetSnapshotAsync(Arg.Any<CancellationToken>()).Returns(AppLockSnapshot.Disabled);

        var bridge = Substitute.For<IDesktopBridgeClient>();
        var tokens = new McpConfirmationTokenService();
        var policy = new McpPolicyGuard(prefs, appLock, bridge, tokens, new McpRuntimeOptions());
        var audit = Substitute.For<IMcpAuditLogService>();
        var exec = new McpToolExecutionContext(policy, audit, SecretRedactor.Instance, TimeProvider.System);

        var ops = Substitute.For<IServiceBusOperations>();
        var resolved = new ResolvedMcpConnection(
            "saved:conn-1",
            "orders-dev",
            "orders-dev.servicebus.windows.net",
            env,
            ConnectionMode.ConnectionString,
            "conn-1",
            null,
            null,
            true,
            ops);

        var resolver = Substitute.For<IMcpConnectionResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(resolved);

        return (resolver, policy, tokens, ops, exec);
    }

    [Fact]
    public async Task ListConnections_NeverExposesConnectionStrings()
    {
        // Arrange
        var (resolver, policy, _, _, exec) = CreateTestHarness();
        var secret = "SuperSecretSasKeyValue999==";
        resolver.ListSavedConnectionsAsync(Arg.Any<CancellationToken>()).Returns([
            new SanitizedConnectionInfo("c1", "prod-orders", ConnectionType.Namespace, "prod.servicebus.windows.net", null, ConnectionEnvironment.Production, true, true, true)
        ]);

        var auth = Substitute.For<IAzureAuthService>();
        var resources = Substitute.For<IAzureResourceService>();
        var bridge = Substitute.For<IDesktopBridgeClient>();

        var sut = new ConnectionTools(resolver, policy, auth, resources, bridge, exec);

        // Act
        var json = await sut.ListConnectionsAsync();

        // Assert
        json.Should().Contain("prod-orders");
        json.Should().Contain("prod.servicebus.windows.net");
        json.Should().NotContain(secret);
        json.Should().NotContain("connectionString");
    }

    [Fact]
    public async Task AnalyzeDeadLetters_ClustersByReasonAndErrorDescription()
    {
        // Arrange
        var (resolver, policy, _, ops, exec) = CreateTestHarness();
        var now = DateTimeOffset.UtcNow;
        var dlqMessages = new List<MessageInfo>
        {
            new("m1", "c1", "application/json", "{\"order\":1}", now.AddMinutes(-10), null, 101, 5, "s1", new Dictionary<string, object>(), Subject: "OrderCreated", DeadLetterReason: "MaxDeliveryCountExceeded", DeadLetterErrorDescription: "Timeout connecting to SQL"),
            new("m2", "c2", "application/json", "{\"order\":2}", now.AddMinutes(-8), null, 102, 5, "s1", new Dictionary<string, object>(), Subject: "OrderCreated", DeadLetterReason: "MaxDeliveryCountExceeded", DeadLetterErrorDescription: "Timeout connecting to SQL"),
            new("m3", "c3", "application/json", "{\"order\":3}", now.AddMinutes(-2), null, 103, 1, "s2", new Dictionary<string, object>(), Subject: "PaymentFailed", DeadLetterReason: "ValidationError", DeadLetterErrorDescription: "Missing currency")
        };

        ops.PeekMessagesAsync("orders-q", null, Arg.Any<int>(), Arg.Any<long?>(), true, false, null, Arg.Any<CancellationToken>())
            .Returns(dlqMessages);

        var sut = new MessageInspectionTools(
            resolver,
            policy,
            new McpEntityMetadataCache(),
            new CorrelationMessageComparisonService(),
            Substitute.For<IDesktopBridgeClient>(),
            exec);

        // Act
        var json = await sut.AnalyzeDeadLettersAsync("orders-q", sampleSize: 50);
        using var doc = JsonDocument.Parse(json);

        // Assert
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("sampledCount").GetInt32().Should().Be(3);
        doc.RootElement.GetProperty("clusterCount").GetInt32().Should().Be(2);
        var firstCluster = doc.RootElement.GetProperty("clusters")[0];
        firstCluster.GetProperty("reason").GetString().Should().Be("MaxDeliveryCountExceeded");
        firstCluster.GetProperty("count").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task SearchMessages_FiltersByBodyAndApplicationProperty()
    {
        // Arrange
        var (resolver, policy, _, ops, exec) = CreateTestHarness();
        var now = DateTimeOffset.UtcNow;
        var messages = new List<MessageInfo>
        {
            new("m1", "corr-1", "application/json", "{\"customer\":\"Alice\"}", now, null, 1, 1, null, new Dictionary<string, object> { ["region"] = "eu" }),
            new("m2", "corr-2", "application/json", "{\"customer\":\"Bob\"}", now, null, 2, 1, null, new Dictionary<string, object> { ["region"] = "us" })
        };

        ops.GetQueueInfoAsync("orders-q", Arg.Any<CancellationToken>()).Returns((QueueInfo?)null);
        ops.PeekMessagesAsync("orders-q", null, Arg.Any<int>(), Arg.Any<long?>(), false, false, null, Arg.Any<CancellationToken>())
            .Returns(messages);

        var sut = new MessageInspectionTools(
            resolver,
            policy,
            new McpEntityMetadataCache(),
            new CorrelationMessageComparisonService(),
            Substitute.For<IDesktopBridgeClient>(),
            exec);

        // Act
        var json = await sut.SearchMessagesAsync("orders-q", bodyContains: "bob", propertyKey: "region", propertyValueContains: "us");
        using var doc = JsonDocument.Parse(json);

        // Assert
        doc.RootElement.GetProperty("scannedCount").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("matchedCount").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("matches")[0].GetProperty("messageId").GetString().Should().Be("m2");
    }

    [Fact]
    public async Task SendMessage_RendersTemplateAndEnforcesDryRunConfirmationForProduction()
    {
        // Arrange
        var (resolver, policy, tokens, ops, exec) = CreateTestHarness(
            mode: McpPermissionMode.Standard,
            env: ConnectionEnvironment.Production,
            allowProductionWrites: true);

        var savedStore = Substitute.For<ISavedMessageStore>();
        savedStore.LoadAsync(Arg.Any<CancellationToken>()).Returns([
            new SavedMessage
            {
                Id = "tpl-1",
                Name = "OrderEvent",
                Body = "{\"orderId\":\"{{orderId}}\"}",
                ContentType = "application/json"
            }
        ]);

        var sut = new MessageSendAndScheduleTools(
            resolver,
            policy,
            tokens,
            savedStore,
            Substitute.For<IScheduledMessageStore>(),
            Substitute.For<IScheduledMessageManagementService>(),
            TimeProvider.System,
            exec);

        // Act 1: Dry run issues confirmationToken
        var dryJson = await sut.SendMessageAsync(
            "orders-q",
            templateName: "OrderEvent",
            templateValuesJson: "{\"orderId\":\"ORD-42\"}",
            dryRun: true);
        using var dryDoc = JsonDocument.Parse(dryJson);
        dryDoc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        var confirmToken = dryDoc.RootElement.GetProperty("confirmationToken").GetString();
        confirmToken.Should().NotBeNullOrWhiteSpace();
        dryDoc.RootElement.GetProperty("preview").GetProperty("body").GetString().Should().Be("{\"orderId\":\"ORD-42\"}");

        // Act 2: Execute with confirmationToken + acknowledgeProduction sends rendered payload
        var execJson = await sut.SendMessageAsync(
            "orders-q",
            templateName: "OrderEvent",
            templateValuesJson: "{\"orderId\":\"ORD-42\"}",
            dryRun: false,
            confirmationToken: confirmToken,
            acknowledgeProduction: true);
        using var execDoc = JsonDocument.Parse(execJson);
        execDoc.RootElement.GetProperty("sent").GetBoolean().Should().BeTrue();

        await ops.Received(1).SendMessageAsync(
            "orders-q",
            "{\"orderId\":\"ORD-42\"}",
            Arg.Any<IDictionary<string, object>?>(),
            "application/json",
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<TimeSpan?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PurgeMessages_RequiresPreviewTokenAndFullMode()
    {
        // Arrange
        var (resolver, policy, tokens, ops, exec) = CreateTestHarness(mode: McpPermissionMode.Full);
        ops.PreviewPurgeMessagesAsync("orders-q", null, true, Arg.Any<CancellationToken>())
            .Returns(new BulkOperationPreview(BulkOperationType.Purge, "orders-q (DLQ)", 12, ["m1"], ["Destructive"], IsHighRisk: true));
        ops.PurgeMessagesDetailedAsync("orders-q", null, true, null, false, Arg.Any<CancellationToken>())
            .Returns(new BulkOperationExecutionResult(BulkOperationType.Purge, 12, 12, [], "Purged 12 messages"));

        var sut = new TopologyAndAdminTools(
            resolver, policy, tokens, new McpEntityMetadataCache(), new NamespaceTopologyService(), exec);

        // Act 1: Preview
        var previewJson = await sut.PurgeOrDeleteMessagesAsync("purge", "orders-q", deadLetter: true, preview: true);
        using var previewDoc = JsonDocument.Parse(previewJson);
        var token = previewDoc.RootElement.GetProperty("confirmationToken").GetString();
        token.Should().NotBeNullOrWhiteSpace();

        // Act 2: Execute without token fails
        var noTokenJson = await sut.PurgeOrDeleteMessagesAsync("purge", "orders-q", deadLetter: true, preview: false);
        using var noTokenDoc = JsonDocument.Parse(noTokenJson);
        noTokenDoc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        noTokenDoc.RootElement.GetProperty("code").GetString().Should().Be("CONFIRMATION_REQUIRED");

        // Act 3: Execute with valid token succeeds
        var execJson = await sut.PurgeOrDeleteMessagesAsync("purge", "orders-q", deadLetter: true, preview: false, confirmationToken: token);
        using var execDoc = JsonDocument.Parse(execJson);
        execDoc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        execDoc.RootElement.GetProperty("succeededCount").GetInt32().Should().Be(12);
    }

    [Fact]
    public async Task ManageEntity_RejectsToken_WhenRuleFilterChangesAfterDryRun()
    {
        // Arrange
        var (resolver, policy, tokens, ops, exec) = CreateTestHarness(
            mode: McpPermissionMode.Standard,
            env: ConnectionEnvironment.Production,
            allowProductionWrites: true);
        var sut = new TopologyAndAdminTools(
            resolver, policy, tokens, new McpEntityMetadataCache(), new NamespaceTopologyService(), exec);

        var dryJson = await sut.ManageEntityAsync(
            "create", "rule", "orders", subscriptionName: "eu", ruleName: "eu-only",
            sqlFilterExpression: "region = 'EU'", dryRun: true);
        using var dryDoc = JsonDocument.Parse(dryJson);
        var token = dryDoc.RootElement.GetProperty("confirmationToken").GetString();

        // Act: execute with a different filter than the user approved
        var execJson = await sut.ManageEntityAsync(
            "create", "rule", "orders", subscriptionName: "eu", ruleName: "eu-only",
            sqlFilterExpression: "1 = 0", confirmationToken: token, acknowledgeProduction: true);
        using var execDoc = JsonDocument.Parse(execJson);

        // Assert
        execDoc.RootElement.GetProperty("code").GetString().Should().Be("CONFIRMATION_MISMATCH");
        await ops.DidNotReceiveWithAnyArgs().CreateSubscriptionRuleAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task GetNamespaceOverview_AggregatesCountsAndRanksDeadLetterHotspots()
    {
        // Arrange
        var (resolver, policy, _, ops, exec) = CreateTestHarness();
        ops.GetQueuesAsync(Arg.Any<CancellationToken>()).Returns([
            new QueueInfo("healthy-q", 5, 5, 0, 0, 1024, DateTimeOffset.UtcNow, false, TimeSpan.FromDays(1), TimeSpan.FromMinutes(1)),
            new QueueInfo("broken-q", 30, 10, 20, 0, 4096, DateTimeOffset.UtcNow, false, TimeSpan.FromDays(1), TimeSpan.FromMinutes(1))
        ]);
        ops.GetTopicsAsync(Arg.Any<CancellationToken>()).Returns([]);

        var alertService = Substitute.For<IAlertService>();
        alertService.ActiveAlerts.Returns([]);
        alertService.EvaluateAlertsAsync(Arg.Any<IEnumerable<QueueInfo>>(), Arg.Any<IEnumerable<SubscriptionInfo>>(), Arg.Any<string?>())
            .Returns([]);

        var sut = new EntityDiscoveryTools(resolver, policy, new NamespaceInboxScoringService(), alertService, exec);

        // Act
        var json = await sut.GetNamespaceOverviewAsync();
        using var doc = JsonDocument.Parse(json);

        // Assert
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("summary").GetProperty("totalDeadLetterMessages").GetInt64().Should().Be(20);
        doc.RootElement.GetProperty("topPriorityEntities")[0].GetProperty("entityName").GetString().Should().Be("broken-q");
    }
}
