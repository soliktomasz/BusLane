namespace BusLane.Services.Mcp;

using System.Runtime.InteropServices;
using System.Text.Json;

public enum McpClientTarget
{
    ClaudeDesktop,
    ClaudeCode,
    VsCode,
    Cursor,
    Antigravity,
    Codex
}

/// <summary>
/// Resolves the installed <c>buslane-mcp</c> binary path and generates ready-to-use configuration snippets for major MCP clients.
/// </summary>
public static class McpClientConfigGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string ResolveBinaryPath(string? baseDirectory = null)
    {
        var baseDir = baseDirectory ?? AppContext.BaseDirectory;
        var exeName = OperatingSystem.IsWindows() ? "buslane-mcp.exe" : "buslane-mcp";

        var candidate = Path.Combine(baseDir, exeName);
        if (File.Exists(candidate))
        {
            return candidate;
        }

        // Dev fallback when running `dotnet run` inside the repository.
        var devCandidate = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "BusLane.Mcp", "bin", "Debug", "net11.0", RuntimeInformation.RuntimeIdentifier, exeName));
        if (File.Exists(devCandidate))
        {
            return devCandidate;
        }

        return candidate;
    }

    /// <summary>
    /// Returns a warning when the resolved binary path only exists while BusLane runs, otherwise <see langword="null"/>.
    /// </summary>
    public static string? GetBinaryPathWarning(string? appImagePath = null)
    {
        // An AppImage runs from a temporary mount (/tmp/.mount_*) that disappears when BusLane closes.
        var appImage = appImagePath ?? Environment.GetEnvironmentVariable("APPIMAGE");
        return string.IsNullOrWhiteSpace(appImage)
            ? null
            : "BusLane is running as an AppImage, so this path only exists while BusLane is open. MCP clients will fail to start buslane-mcp after BusLane closes.";
    }

    public static string GetDisplayName(McpClientTarget target) => target switch
    {
        McpClientTarget.ClaudeDesktop => "Claude Desktop (claude_desktop_config.json)",
        McpClientTarget.ClaudeCode => "Claude Code (CLI)",
        McpClientTarget.VsCode => "VS Code (.vscode/mcp.json)",
        McpClientTarget.Cursor => "Cursor / Windsurf (mcp.json)",
        McpClientTarget.Antigravity => "Antigravity (mcp_config.json)",
        McpClientTarget.Codex => "Codex (~/.codex/config.toml)",
        _ => target.ToString()
    };

    public static string GenerateSnippet(
        McpClientTarget target,
        string? binaryPath = null,
        bool readOnlyFlag = false,
        string? defaultConnectionName = null)
    {
        var path = string.IsNullOrWhiteSpace(binaryPath) ? ResolveBinaryPath() : binaryPath.Trim();
        var args = new List<string>();
        if (readOnlyFlag)
        {
            args.Add("--read-only");
        }

        if (!string.IsNullOrWhiteSpace(defaultConnectionName))
        {
            args.Add("--connection");
            args.Add(defaultConnectionName.Trim());
        }

        return target switch
        {
            McpClientTarget.ClaudeCode => BuildClaudeCodeCommand(path, args),
            McpClientTarget.VsCode => JsonSerializer.Serialize(new
            {
                servers = new Dictionary<string, object>
                {
                    ["buslane"] = new
                    {
                        type = "stdio",
                        command = path,
                        args
                    }
                }
            }, JsonOptions),
            McpClientTarget.Codex => BuildCodexToml(path, args),
            _ => JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["buslane"] = new
                    {
                        command = path,
                        args
                    }
                }
            }, JsonOptions)
        };
    }

    private static string BuildClaudeCodeCommand(string path, IReadOnlyList<string> args)
    {
        var quotedPath = path.Contains(' ') ? $"\"{path}\"" : path;
        if (args.Count == 0)
        {
            return $"claude mcp add buslane -- {quotedPath}";
        }

        var formattedArgs = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        return $"claude mcp add buslane -- {quotedPath} {formattedArgs}";
    }

    private static string BuildCodexToml(string path, IReadOnlyList<string> args)
    {
        var escapedPath = path.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var escapedArgs = string.Join(", ", args.Select(a => $"\"{a.Replace("\\", "\\\\").Replace("\"", "\\\"")}\""));
        return $"""
            [mcp_servers.buslane]
            command = "{escapedPath}"
            args = [{escapedArgs}]
            """;
    }
}
