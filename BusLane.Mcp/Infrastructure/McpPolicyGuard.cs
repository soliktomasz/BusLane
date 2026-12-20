namespace BusLane.Mcp.Infrastructure;

using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.Abstractions;
using BusLane.Services.Security;

/// <summary>
/// Enforces BusLane MCP security policy: App Lock checks, permission profiles, and Production write guardrails.
/// </summary>
public interface IMcpPolicyGuard
{
    McpPermissionMode GetEffectiveMode();
    bool AreProductionWritesAllowed();
    Task EnsureAccessAllowedAsync(CancellationToken ct = default);
    Task EnsureOperationAllowedAsync(
        McpPermissionMode requiredMode,
        ConnectionEnvironment environment,
        string operationName,
        bool requiresConfirmation = false,
        string? confirmationToken = null,
        string? confirmationFingerprint = null,
        bool acknowledgeProduction = false,
        CancellationToken ct = default);
}

public sealed class McpPolicyGuard : IMcpPolicyGuard
{
    private readonly IPreferencesService _preferences;
    private readonly IAppLockService _appLock;
    private readonly IDesktopBridgeClient _bridge;
    private readonly IMcpConfirmationTokenService _confirmationTokens;
    private readonly McpRuntimeOptions _runtimeOptions;

    public McpPolicyGuard(
        IPreferencesService preferences,
        IAppLockService appLock,
        IDesktopBridgeClient bridge,
        IMcpConfirmationTokenService confirmationTokens,
        McpRuntimeOptions runtimeOptions)
    {
        _preferences = preferences;
        _appLock = appLock;
        _bridge = bridge;
        _confirmationTokens = confirmationTokens;
        _runtimeOptions = runtimeOptions;
    }

    public McpPermissionMode GetEffectiveMode()
    {
        _preferences.Load();
        var configured = McpRuntimeOptions.ParseMode(_preferences.McpPermissionMode);
        return McpRuntimeOptions.Narrow(configured, _runtimeOptions.CliModeLimit);
    }

    public bool AreProductionWritesAllowed()
    {
        _preferences.Load();
        return _preferences.McpAllowProductionWrites && !_runtimeOptions.DenyProductionWrites;
    }

    public async Task EnsureAccessAllowedAsync(CancellationToken ct = default)
    {
        _preferences.Load();
        var lockSnapshot = await _appLock.GetSnapshotAsync(ct);
        if (!lockSnapshot.IsEnabled)
        {
            return;
        }

        if (_preferences.McpAllowHeadlessWhenAppLocked)
        {
            return;
        }

        // If the running desktop app bridge reports an already-unlocked session, allow access.
        var workspace = await _bridge.TryGetWorkspaceAsync(ct);
        if (workspace is { IsAppLocked: false })
        {
            return;
        }

        throw new McpToolException(
            "APP_LOCKED",
            "BusLane App Lock is enabled, so headless MCP access is blocked by default.",
            "Unlock the running BusLane desktop app with the MCP desktop bridge enabled, or explicitly opt in to headless MCP access under Settings -> MCP Server.");
    }

    public async Task EnsureOperationAllowedAsync(
        McpPermissionMode requiredMode,
        ConnectionEnvironment environment,
        string operationName,
        bool requiresConfirmation = false,
        string? confirmationToken = null,
        string? confirmationFingerprint = null,
        bool acknowledgeProduction = false,
        CancellationToken ct = default)
    {
        await EnsureAccessAllowedAsync(ct);

        var effectiveMode = GetEffectiveMode();
        if (effectiveMode < requiredMode)
        {
            throw new McpToolException(
                "PERMISSION_DENIED",
                $"Operation '{operationName}' requires MCP mode '{requiredMode}', but current mode is '{effectiveMode}'.",
                $"Switch BusLane Settings -> MCP Server mode to '{requiredMode}' (and remove stricter CLI --mode flags) to enable this operation.");
        }

        var isWrite = requiredMode > McpPermissionMode.ReadOnly;
        var isProduction = environment == ConnectionEnvironment.Production;

        if (isWrite && isProduction && !AreProductionWritesAllowed())
        {
            throw new McpToolException(
                "PRODUCTION_WRITE_BLOCKED",
                $"Operation '{operationName}' is blocked because the target connection is tagged as Production.",
                "Enable 'Allow Production writes' in BusLane Settings -> MCP Server (and omit --deny-production), or run a preview/dryRun call instead.");
        }

        if (isWrite && isProduction && !acknowledgeProduction)
        {
            throw new McpToolException(
                "PRODUCTION_ACKNOWLEDGMENT_REQUIRED",
                $"Operation '{operationName}' targets a Production connection and requires explicit acknowledgment.",
                "Re-run the tool with acknowledgeProduction=true after confirming the impact with the user.");
        }

        if (requiresConfirmation || (isWrite && isProduction && !string.IsNullOrWhiteSpace(confirmationFingerprint)))
        {
            if (string.IsNullOrWhiteSpace(confirmationFingerprint))
            {
                throw new InvalidOperationException("Confirmation fingerprint must be provided when confirmation is required.");
            }

            _confirmationTokens.ConsumeOrThrow(confirmationToken, operationName, confirmationFingerprint);
        }
    }
}
