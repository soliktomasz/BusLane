namespace BusLane.Mcp.Infrastructure;

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.Infrastructure;

/// <summary>
/// Client that discovers and communicates with an optional running BusLane desktop loopback bridge.
/// Falls back gracefully to <see langword="null"/> when the desktop app is closed or the bridge is disabled.
/// </summary>
public interface IDesktopBridgeClient
{
    Task<McpWorkspaceSnapshot?> TryGetWorkspaceAsync(CancellationToken ct = default);
    Task<IReadOnlyList<CorrelationGroup>?> TryGetCorrelationGroupsAsync(CancellationToken ct = default);
    Task<McpNavigationResult?> TryNavigateAsync(McpNavigationRequest request, CancellationToken ct = default);
}

public sealed class DesktopBridgeClient : IDesktopBridgeClient, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _runtimePath;
    private readonly bool _disabled;
    private readonly HttpClient _http;

    public DesktopBridgeClient(McpRuntimeOptions options, string? runtimePath = null)
    {
        _disabled = options.DisableDesktopBridge;
        _runtimePath = runtimePath ?? AppPaths.McpRuntime;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(2)
        };
    }

    public async Task<McpWorkspaceSnapshot?> TryGetWorkspaceAsync(CancellationToken ct = default)
    {
        var runtime = TryReadRuntimeInfo();
        if (runtime == null)
        {
            return null;
        }

        try
        {
            using var req = CreateRequest(HttpMethod.Get, runtime, "/api/workspace");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadFromJsonAsync<McpWorkspaceSnapshot>(JsonOptions, ct);
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<CorrelationGroup>?> TryGetCorrelationGroupsAsync(CancellationToken ct = default)
    {
        var runtime = TryReadRuntimeInfo();
        if (runtime == null)
        {
            return null;
        }

        try
        {
            using var req = CreateRequest(HttpMethod.Get, runtime, "/api/correlation");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadFromJsonAsync<List<CorrelationGroup>>(JsonOptions, ct);
        }
        catch
        {
            return null;
        }
    }

    public async Task<McpNavigationResult?> TryNavigateAsync(McpNavigationRequest request, CancellationToken ct = default)
    {
        var runtime = TryReadRuntimeInfo();
        if (runtime == null)
        {
            return null;
        }

        try
        {
            using var req = CreateRequest(HttpMethod.Post, runtime, "/api/navigate");
            req.Content = JsonContent.Create(request, options: JsonOptions);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadFromJsonAsync<McpNavigationResult>(JsonOptions, ct);
        }
        catch
        {
            return null;
        }
    }

    private McpRuntimeInfo? TryReadRuntimeInfo()
    {
        if (_disabled || !File.Exists(_runtimePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(_runtimePath);
            var info = JsonSerializer.Deserialize<McpRuntimeInfo>(json, JsonOptions);
            if (info == null || info.Port <= 0 || info.Port > 65535 || string.IsNullOrWhiteSpace(info.Token))
            {
                return null;
            }

            return info;
        }
        catch
        {
            return null;
        }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, McpRuntimeInfo runtime, string path)
    {
        var request = new HttpRequestMessage(method, $"http://127.0.0.1:{runtime.Port}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runtime.Token);
        return request;
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
