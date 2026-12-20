namespace BusLane.Mcp.Infrastructure;

using BusLane.Models.Mcp;

/// <summary>
/// Effective runtime options parsed from CLI arguments for <c>buslane-mcp</c>.
/// CLI flags can narrow permissions further than saved BusLane preferences, but never widen them.
/// </summary>
public sealed record McpRuntimeOptions
{
    public McpPermissionMode? CliModeLimit { get; init; }
    public string? InitialConnection { get; init; }
    public bool DenyProductionWrites { get; init; }
    public bool DisableDesktopBridge { get; init; }
    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }

    public static McpRuntimeOptions Parse(string[] args)
    {
        McpPermissionMode? modeLimit = null;
        string? initialConnection = null;
        var denyProduction = false;
        var disableBridge = false;
        var showHelp = false;
        var showVersion = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--help":
                case "-h":
                    showHelp = true;
                    break;
                case "--version":
                case "-v":
                    showVersion = true;
                    break;
                case "--read-only":
                    modeLimit = McpPermissionMode.ReadOnly;
                    break;
                case "--deny-production":
                    denyProduction = true;
                    break;
                case "--no-bridge":
                    disableBridge = true;
                    break;
                case "--mode" when i + 1 < args.Length:
                    modeLimit = ParseMode(args[++i]);
                    break;
                case "--connection" when i + 1 < args.Length:
                    initialConnection = args[++i];
                    break;
            }
        }

        return new McpRuntimeOptions
        {
            CliModeLimit = modeLimit,
            InitialConnection = initialConnection,
            DenyProductionWrites = denyProduction,
            DisableDesktopBridge = disableBridge,
            ShowHelp = showHelp,
            ShowVersion = showVersion
        };
    }

    public static McpPermissionMode ParseMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return McpPermissionMode.ReadOnly;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "read-only" or "readonly" or "read" => McpPermissionMode.ReadOnly,
            "standard" or "safe-write" or "write" => McpPermissionMode.Standard,
            "full" or "admin" => McpPermissionMode.Full,
            _ => McpPermissionMode.ReadOnly
        };
    }

    public static McpPermissionMode Narrow(McpPermissionMode configured, McpPermissionMode? cliLimit)
    {
        if (!cliLimit.HasValue)
        {
            return configured;
        }

        return (McpPermissionMode)Math.Min((int)configured, (int)cliLimit.Value);
    }
}
