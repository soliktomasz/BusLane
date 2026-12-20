namespace BusLane.Mcp;

using BusLane.Mcp.Infrastructure;
using BusLane.Services.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Serilog;
using Serilog.Events;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var options = McpRuntimeOptions.Parse(args);

        if (options.ShowHelp)
        {
            PrintHelp();
            return 0;
        }

        if (options.ShowVersion)
        {
            var version = new VersionService(typeof(Program).Assembly);
            Console.WriteLine($"buslane-mcp {version.InformationalVersion}");
            return 0;
        }

        ConfigureLogging();

        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(Log.Logger, dispose: false);
        });

        var services = new ServiceCollection();
        services.AddSingleton(loggerFactory);
        McpServerFactory.ConfigureServices(services, options);

        await using var serviceProvider = services.BuildServiceProvider();
        using var shutdownCts = new CancellationTokenSource();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { shutdownCts.Cancel(); } catch { }
        };

        try
        {
            Log.Information("Starting BusLane MCP server over stdio");

            var serverOptions = McpServerFactory.CreateServerOptions(serviceProvider);
            await using var transport = new StdioServerTransport(serverOptions, loggerFactory);
            await using var server = McpServer.Create(transport, serverOptions, loggerFactory, serviceProvider);

            await server.RunAsync(shutdownCts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Log.Information("BusLane MCP server stopped gracefully");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "BusLane MCP server terminated unexpectedly");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static void ConfigureLogging()
    {
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BusLane",
            "logs",
            "buslane-mcp-.log");

        // CRITICAL: In stdio MCP transport, stdout is exclusively reserved for JSON-RPC frames.
        // Route all console logs strictly to stderr.
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Console(
                standardErrorFromLevel: LogEventLevel.Verbose,
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(
                logPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            buslane-mcp — Model Context Protocol (MCP) server for BusLane Azure Service Bus Manager

            USAGE:
              buslane-mcp [options]

            OPTIONS:
              --mode <read-only|standard|full>  Cap the maximum permission level for this session.
                                                (Cannot widen beyond BusLane Settings -> MCP Server.)
              --read-only                       Shorthand for --mode read-only.
              --connection <name|id|endpoint>   Pin an initial default Service Bus connection.
              --deny-production                 Force-block all writes on Production-tagged connections.
              --no-bridge                       Disable auto-discovery of the running BusLane desktop bridge.
              -v, --version                     Print version information.
              -h, --help                        Show this help text.
            """);
    }
}
