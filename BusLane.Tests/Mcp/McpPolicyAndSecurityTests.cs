namespace BusLane.Tests.Mcp;

using BusLane.Mcp.Infrastructure;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Models.Security;
using BusLane.Services.Abstractions;
using BusLane.Services.Auth;
using BusLane.Services.ServiceBus;
using BusLane.Services.Storage;
using BusLane.Services.Infrastructure;
using BusLane.Services.Mcp;
using BusLane.Services.Security;
using FluentAssertions;
using NSubstitute;

public class McpPolicyAndSecurityTests
{
    [Fact]
    public void RuntimeOptions_ParseAndNarrow_NeverWidensBeyondConfiguredMode()
    {
        // Arrange
        var opts = McpRuntimeOptions.Parse(["--mode", "full", "--connection", "dev-ns", "--deny-production", "--no-bridge"]);

        // Act
        var narrowed = McpRuntimeOptions.Narrow(McpPermissionMode.ReadOnly, opts.CliModeLimit);
        var capped = McpRuntimeOptions.Narrow(McpPermissionMode.Full, McpPermissionMode.Standard);

        // Assert
        opts.InitialConnection.Should().Be("dev-ns");
        opts.DenyProductionWrites.Should().BeTrue();
        opts.DisableDesktopBridge.Should().BeTrue();
        narrowed.Should().Be(McpPermissionMode.ReadOnly);
        capped.Should().Be(McpPermissionMode.Standard);
    }

    [Fact]
    public void SecretRedactor_RedactsSasKeysTokensAndWebhookSecrets()
    {
        // Arrange
        var input = "Endpoint=sb://orders.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=AbCdEf123456==; Bearer eyJhbGciOi.payload.sig https://hooks.example.com/hook?sig=secret123";

        // Act
        var defaultRedacted = SecretRedactor.Instance.RedactSecrets(input);
        var hostRedacted = SecretRedactor.Instance.RedactSecrets(input, redactHostnames: true);

        // Assert
        defaultRedacted.Should().NotContain("AbCdEf123456==");
        defaultRedacted.Should().NotContain("eyJhbGciOi");
        defaultRedacted.Should().NotContain("secret123");
        defaultRedacted.Should().Contain("orders.servicebus.windows.net");

        hostRedacted.Should().NotContain("orders.servicebus.windows.net");
        hostRedacted.Should().Contain("SharedAccessKey=<redacted>");
    }

    [Fact]
    public void ConfirmationTokenService_IssuesSingleUseParameterBoundTokens()
    {
        // Arrange
        var fakeTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var sut = new McpConfirmationTokenService(fakeTime);
        var fp = McpConfirmationTokenService.BuildFingerprint("saved:1", "orders-q", "purge");

        // Act
        var issued = sut.Issue("purge_or_delete_messages", fp, TimeSpan.FromMinutes(2));

        // Wrong fingerprint should fail and consume the token
        var wrongFp = () => sut.ConsumeOrThrow(issued.Token, "purge_or_delete_messages", "other");
        wrongFp.Should().Throw<McpToolException>().Where(e => e.Code == "CONFIRMATION_MISMATCH");

        // Second valid token succeeds once, then fails on replay
        var issued2 = sut.Issue("purge_or_delete_messages", fp, TimeSpan.FromMinutes(2));
        sut.ConsumeOrThrow(issued2.Token, "purge_or_delete_messages", fp);
        var replay = () => sut.ConsumeOrThrow(issued2.Token, "purge_or_delete_messages", fp);
        replay.Should().Throw<McpToolException>().Where(e => e.Code == "INVALID_CONFIRMATION_TOKEN");

        // Expired token fails
        var issued3 = sut.Issue("purge_or_delete_messages", fp, TimeSpan.FromSeconds(10));
        fakeTime.Advance(TimeSpan.FromSeconds(15));
        var expired = () => sut.ConsumeOrThrow(issued3.Token, "purge_or_delete_messages", fp);
        expired.Should().Throw<McpToolException>();
    }

    [Fact]
    public async Task PolicyGuard_BlocksHeadlessAccess_WhenAppLockIsEnabledByDefault()
    {
        // Arrange
        var prefs = Substitute.For<IPreferencesService>();
        prefs.McpPermissionMode.Returns(nameof(McpPermissionMode.ReadOnly));
        prefs.McpAllowHeadlessWhenAppLocked.Returns(false);

        var appLock = Substitute.For<IAppLockService>();
        appLock.GetSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(new AppLockSnapshot(IsEnabled: true, BiometricUnlockEnabled: false));

        var bridge = Substitute.For<IDesktopBridgeClient>();
        bridge.TryGetWorkspaceAsync(Arg.Any<CancellationToken>()).Returns((McpWorkspaceSnapshot?)null);

        var sut = new McpPolicyGuard(prefs, appLock, bridge, new McpConfirmationTokenService(), new McpRuntimeOptions());

        // Act
        var act = () => sut.EnsureAccessAllowedAsync();

        // Assert
        await act.Should().ThrowAsync<McpToolException>().Where(e => e.Code == "APP_LOCKED");
    }

    [Fact]
    public async Task PolicyGuard_AllowsAccess_WhenAppLockEnabledButDesktopBridgeIsUnlocked()
    {
        // Arrange
        var prefs = Substitute.For<IPreferencesService>();
        prefs.McpPermissionMode.Returns(nameof(McpPermissionMode.ReadOnly));
        prefs.McpAllowHeadlessWhenAppLocked.Returns(false);

        var appLock = Substitute.For<IAppLockService>();
        appLock.GetSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(new AppLockSnapshot(IsEnabled: true, BiometricUnlockEnabled: false));

        var bridge = Substitute.For<IDesktopBridgeClient>();
        bridge.TryGetWorkspaceAsync(Arg.Any<CancellationToken>())
            .Returns(new McpWorkspaceSnapshot(IsAppLocked: false, IsAzureAuthenticated: false, null, null, [], 0));

        var sut = new McpPolicyGuard(prefs, appLock, bridge, new McpConfirmationTokenService(), new McpRuntimeOptions());

        // Act & Assert
        await sut.EnsureAccessAllowedAsync();
    }

    [Fact]
    public async Task PolicyGuard_EnforcesPermissionTiersAndProductionGuardrails()
    {
        // Arrange
        var prefs = Substitute.For<IPreferencesService>();
        prefs.McpPermissionMode.Returns(nameof(McpPermissionMode.Standard));
        prefs.McpAllowProductionWrites.Returns(false);

        var appLock = Substitute.For<IAppLockService>();
        appLock.GetSnapshotAsync(Arg.Any<CancellationToken>()).Returns(AppLockSnapshot.Disabled);

        var bridge = Substitute.For<IDesktopBridgeClient>();
        var tokens = new McpConfirmationTokenService();
        var sut = new McpPolicyGuard(prefs, appLock, bridge, tokens, new McpRuntimeOptions());

        // Standard allows Standard on Dev
        await sut.EnsureOperationAllowedAsync(McpPermissionMode.Standard, ConnectionEnvironment.Development, "send_message");

        // Standard blocks Full
        var fullAct = () => sut.EnsureOperationAllowedAsync(McpPermissionMode.Full, ConnectionEnvironment.Development, "purge_or_delete_messages");
        await fullAct.Should().ThrowAsync<McpToolException>().Where(e => e.Code == "PERMISSION_DENIED");

        // Production write blocked when McpAllowProductionWrites is false
        var prodBlocked = () => sut.EnsureOperationAllowedAsync(McpPermissionMode.Standard, ConnectionEnvironment.Production, "send_message");
        await prodBlocked.Should().ThrowAsync<McpToolException>().Where(e => e.Code == "PRODUCTION_WRITE_BLOCKED");

        // Production write requires explicit acknowledgment even when allowed
        prefs.McpAllowProductionWrites.Returns(true);
        var prodUnacked = () => sut.EnsureOperationAllowedAsync(
            McpPermissionMode.Standard, ConnectionEnvironment.Production, "send_message", acknowledgeProduction: false);
        await prodUnacked.Should().ThrowAsync<McpToolException>().Where(e => e.Code == "PRODUCTION_ACKNOWLEDGMENT_REQUIRED");
    }

    [Fact]
    public async Task AuditLogService_PersistsRedactedEntriesAndReadsNewestFirst()
    {
        // Arrange
        var tempPath = Path.Combine(Path.GetTempPath(), $"buslane-mcp-audit-{Guid.NewGuid():N}.jsonl");
        try
        {
            var sut = new McpAuditLogService(tempPath);
            var t1 = DateTimeOffset.UtcNow.AddSeconds(-5);
            var t2 = DateTimeOffset.UtcNow;

            await sut.AppendAsync(new McpAuditEntry(t1, "list_connections", "Success", 12, McpPermissionMode.ReadOnly, Details: "SharedAccessKey=SuperSecretKey123"));
            await sut.AppendAsync(new McpAuditEntry(t2, "peek_messages", "Success", 45, McpPermissionMode.ReadOnly, "dev", ConnectionEnvironment.Development));

            // Act
            var recent = await sut.ReadRecentAsync(10);

            // Assert
            recent.Should().HaveCount(2);
            recent[0].ToolName.Should().Be("peek_messages");
            recent[1].ToolName.Should().Be("list_connections");
            recent[1].Details.Should().NotContain("SuperSecretKey123");
            recent[1].Details.Should().Contain("SharedAccessKey=<redacted>");
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task ConnectionResolver_AzureNamespace_InheritsProductionTagAndAuditsTargetOnRejection()
    {
        // Arrange: "orders-prod" is saved as Production and also reachable through the Azure account
        var storage = Substitute.For<IConnectionStorageService>();
        storage.GetConnectionsAsync().Returns([
            SavedConnection.Create(
                "orders-prod",
                "Endpoint=sb://orders-prod.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=x",
                ConnectionType.Namespace,
                environment: ConnectionEnvironment.Production)
        ]);
        var auth = Substitute.For<IAzureAuthService>();
        auth.IsAuthenticated.Returns(true);
        auth.Credential.Returns(Substitute.For<Azure.Core.TokenCredential>());
        var resources = Substitute.For<IAzureResourceService>();
        resources.GetAzureSubscriptionsAsync(Arg.Any<CancellationToken>()).Returns([new AzureSubscription("sub-1", "Sub")]);
        resources.GetNamespacesAsync("sub-1", Arg.Any<CancellationToken>()).Returns([
            new ServiceBusNamespace("/ns/orders-prod", "orders-prod", "rg", "sub-1", "westeurope", "orders-prod.servicebus.windows.net")
        ]);
        var resolver = new McpConnectionResolver(
            storage,
            Substitute.For<IServiceBusOperationsFactory>(),
            auth,
            resources,
            Substitute.For<IPreferencesService>(),
            Substitute.For<IDesktopBridgeClient>(),
            new McpRuntimeOptions());

        var prefs = Substitute.For<IPreferencesService>();
        prefs.McpPermissionMode.Returns(nameof(McpPermissionMode.Full));
        var appLock = Substitute.For<IAppLockService>();
        appLock.GetSnapshotAsync(Arg.Any<CancellationToken>()).Returns(AppLockSnapshot.Disabled);
        var policy = new McpPolicyGuard(prefs, appLock, Substitute.For<IDesktopBridgeClient>(), new McpConfirmationTokenService(), new McpRuntimeOptions());
        var audit = Substitute.For<IMcpAuditLogService>();
        var exec = new McpToolExecutionContext(policy, audit, SecretRedactor.Instance, TimeProvider.System);

        // Act
        var json = await exec.ExecuteAsync<object>("purge_or_delete_messages", null, async () =>
        {
            var resolved = await resolver.ResolveAsync("azure:/ns/orders-prod");
            await policy.EnsureOperationAllowedAsync(McpPermissionMode.Full, resolved.Environment, "purge_or_delete_messages");
            return (new object(), resolved.Name, resolved.Environment);
        });

        // Assert
        json.Should().Contain("PRODUCTION_WRITE_BLOCKED");
        await audit.Received(1).AppendAsync(
            Arg.Is<McpAuditEntry>(e => e.Outcome == "Rejected" &&
                                       e.ConnectionName == "orders-prod" &&
                                       e.Environment == ConnectionEnvironment.Production),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AuditLogService_KeepsEveryEntry_WhenSeveralProcessesAppendAtOnce()
    {
        // Arrange: one service instance per buslane-mcp process, all on the same file
        var tempPath = Path.Combine(Path.GetTempPath(), $"buslane-mcp-audit-{Guid.NewGuid():N}.jsonl");
        try
        {
            var writers = Enumerable.Range(0, 3).Select(_ => new McpAuditLogService(tempPath)).ToList();

            // Act
            await Task.WhenAll(writers.SelectMany(w => Enumerable.Range(0, 20).Select(i => Task.Run(() =>
                w.AppendAsync(new McpAuditEntry(DateTimeOffset.UtcNow, $"tool-{i}", "Success", 1, McpPermissionMode.ReadOnly))))));

            // Assert
            (await writers[0].ReadRecentAsync(1000)).Should().HaveCount(60);
        }
        finally
        {
            File.Delete(tempPath);
            File.Delete($"{tempPath}.lock");
        }
    }

    [Fact]
    public void ConfirmationFingerprint_KeepsCaseAndPartBoundaries()
    {
        McpConfirmationTokenService.BuildFingerprint("q", "Body")
            .Should().NotBe(McpConfirmationTokenService.BuildFingerprint("q", "body"));
        McpConfirmationTokenService.BuildFingerprint("a|b", "c")
            .Should().NotBe(McpConfirmationTokenService.BuildFingerprint("a", "b|c"));
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
