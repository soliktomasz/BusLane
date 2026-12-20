namespace BusLane.Services.Mcp;

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusLane.Models;
using BusLane.Models.Mcp;
using BusLane.Services.Infrastructure;
using Serilog;

/// <summary>
/// Loopback-only local bridge allowing <c>buslane-mcp</c> to inspect live BusLane tabs,
/// query the in-memory correlation catalog, and deep-link to entities in the running UI.
/// </summary>
public interface IMcpDesktopBridgeService : IDisposable
{
    bool IsRunning { get; }
    int? ActivePort { get; }
    string StatusText { get; }
    event EventHandler? StatusChanged;

    void Start(
        Func<Task<McpWorkspaceSnapshot>> workspaceProvider,
        Func<IReadOnlyList<CorrelationGroup>> correlationProvider,
        Func<McpNavigationRequest, Task<McpNavigationResult>> navigationHandler,
        int preferredPort = 0);

    void Stop();
}

public sealed class McpDesktopBridgeService : IMcpDesktopBridgeService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly IVersionService _versionService;
    private readonly string _runtimePath;
    private readonly object _gate = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private string? _token;
    private int? _port;
    private Func<Task<McpWorkspaceSnapshot>>? _workspaceProvider;
    private Func<IReadOnlyList<CorrelationGroup>>? _correlationProvider;
    private Func<McpNavigationRequest, Task<McpNavigationResult>>? _navigationHandler;

    public bool IsRunning => _listener?.IsListening == true;
    public int? ActivePort => _port;
    public string StatusText => IsRunning && _port.HasValue
        ? $"Running on 127.0.0.1:{_port.Value}"
        : "Stopped";

    public event EventHandler? StatusChanged;

    public McpDesktopBridgeService(IVersionService versionService, string? runtimePath = null)
    {
        _versionService = versionService;
        _runtimePath = runtimePath ?? AppPaths.McpRuntime;
    }

    public void Start(
        Func<Task<McpWorkspaceSnapshot>> workspaceProvider,
        Func<IReadOnlyList<CorrelationGroup>> correlationProvider,
        Func<McpNavigationRequest, Task<McpNavigationResult>> navigationHandler,
        int preferredPort = 0)
    {
        lock (_gate)
        {
            if (IsRunning)
            {
                return;
            }

            _workspaceProvider = workspaceProvider;
            _correlationProvider = correlationProvider;
            _navigationHandler = navigationHandler;

            var port = preferredPort is > 1024 and <= 65535
                ? preferredPort
                : AllocateEphemeralLoopbackPort();

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _listener = listener;
            _port = port;
            _token = token;
            _cts = new CancellationTokenSource();

            var runtimeInfo = new McpRuntimeInfo(
                port,
                token,
                Environment.ProcessId,
                DateTimeOffset.UtcNow,
                _versionService.InformationalVersion);

            AppPaths.CreateSecureFile(_runtimePath, JsonSerializer.Serialize(runtimeInfo, JsonOptions));

            _acceptLoop = Task.Run(() => ListenLoopAsync(listener, _cts.Token));
            Log.Information("Started BusLane MCP desktop bridge on 127.0.0.1:{Port}", port);
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Stop()
    {
        HttpListener? listener;
        CancellationTokenSource? cts;

        lock (_gate)
        {
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
            _port = null;
            _token = null;
            _acceptLoop = null;
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); listener?.Close(); } catch { }
        try { cts?.Dispose(); } catch { }

        TryDeleteRuntimeFile();
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ListenLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(context), CancellationToken.None);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context)
    {
        try
        {
            if (!IsValidOrigin(context.Request))
            {
                await WriteJsonAsync(context.Response, HttpStatusCode.Forbidden, new { error = "Forbidden origin" });
                return;
            }

            if (!IsAuthorized(context.Request))
            {
                await WriteJsonAsync(context.Response, HttpStatusCode.Unauthorized, new { error = "Unauthorized" });
                return;
            }

            var path = context.Request.Url?.AbsolutePath?.TrimEnd('/') ?? string.Empty;
            var method = context.Request.HttpMethod;

            if (method == "GET" && path.Equals("/api/workspace", StringComparison.OrdinalIgnoreCase))
            {
                var snapshot = await (_workspaceProvider?.Invoke()
                    ?? Task.FromResult(new McpWorkspaceSnapshot(false, false, null, null, [], 0)));
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, snapshot);
                return;
            }

            if (method == "GET" && path.Equals("/api/correlation", StringComparison.OrdinalIgnoreCase))
            {
                var groups = _correlationProvider?.Invoke() ?? [];
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, groups);
                return;
            }

            if (method == "POST" && path.Equals("/api/navigate", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var navRequest = JsonSerializer.Deserialize<McpNavigationRequest>(body, JsonOptions);
                if (navRequest == null)
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { error = "Invalid navigation payload" });
                    return;
                }

                var result = await (_navigationHandler?.Invoke(navRequest)
                    ?? Task.FromResult(new McpNavigationResult(false, "Navigation handler unavailable")));
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, result);
                return;
            }

            await WriteJsonAsync(context.Response, HttpStatusCode.NotFound, new { error = "Not found" });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "MCP desktop bridge request failed");
            try
            {
                await WriteJsonAsync(context.Response, HttpStatusCode.InternalServerError, new { error = "Bridge request failed" });
            }
            catch
            {
                // Ignore response write errors on aborted connections.
            }
        }
    }

    private bool IsAuthorized(HttpListenerRequest request)
    {
        var expected = _token;
        if (string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        var header = request.Headers["Authorization"];
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var provided = header["Bearer ".Length..].Trim();
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private static bool IsValidOrigin(HttpListenerRequest request)
    {
        var origin = request.Headers["Origin"];
        if (string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback;
    }

    private static async Task WriteJsonAsync<T>(HttpListenerResponse response, HttpStatusCode status, T payload)
    {
        response.StatusCode = (int)status;
        response.ContentType = "application/json; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.OutputStream.Close();
    }

    private static int AllocateEphemeralLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private void TryDeleteRuntimeFile()
    {
        try
        {
            if (File.Exists(_runtimePath))
            {
                File.Delete(_runtimePath);
            }
        }
        catch
        {
            // Ignore cleanup failure on shutdown.
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
