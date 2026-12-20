namespace BusLane.Mcp.Infrastructure;

using System.ComponentModel;
using System.Reflection;
using BusLane.Mcp.Prompts;
using BusLane.Mcp.Resources;
using BusLane.Mcp.Tools;
using BusLane.Models.Logging;
using BusLane.Services.Abstractions;
using BusLane.Services.Auth;
using BusLane.Services.Diagnostics;
using BusLane.Services.Infrastructure;
using BusLane.Services.Mcp;
using BusLane.Services.Monitoring;
using BusLane.Services.Security;
using BusLane.Services.ServiceBus;
using BusLane.Services.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

/// <summary>
/// Builds DI container and <see cref="McpServerOptions"/> for both stdio production runs and in-memory integration tests.
/// </summary>
public static class McpServerFactory
{
    public const string DefaultServerInstructions = """
        BusLane MCP Server gives you safe, structured access to the user's saved Azure Service Bus connections, Azure RBAC namespaces, message templates, topology tools, and diagnostics.

        Guidelines:
        - Start with `list_connections` or `get_namespace_overview` to understand available namespaces and dead-letter/alert hotspots.
        - Connection strings and secrets are never exposed; address connections by name, ID, endpoint, or `azure:<namespaceId>`.
        - Default mode is `read-only`. Write operations require `standard` mode and destructive operations (purge, bulk delete, entity delete) require `full` mode configured in BusLane Settings -> MCP Server.
        - Production-tagged connections require explicit preview/dryRun confirmationToken + acknowledgeProduction=true before any write.
        - Prefer `search_messages` and `analyze_dead_letters` over peeking large raw batches to keep responses concise.
        """;

    private static readonly Type[] ToolTypes =
    [
        typeof(ConnectionTools),
        typeof(EntityDiscoveryTools),
        typeof(MessageInspectionTools),
        typeof(MessageSendAndScheduleTools),
        typeof(ReplayAndRemediationTools),
        typeof(PeekLockLeaseTools),
        typeof(TopologyAndAdminTools),
        typeof(MonitoringAndDiagnosticsTools),
        typeof(WorkspaceBridgeTools)
    ];

    private static readonly Type[] ResourceTypes =
    [
        typeof(BusLaneResources)
    ];

    private static readonly Type[] PromptTypes =
    [
        typeof(BusLanePrompts)
    ];

    public static void ConfigureServices(IServiceCollection services, McpRuntimeOptions runtimeOptions)
    {
        services.AddSingleton(runtimeOptions);
        services.AddSingleton(TimeProvider.System);

        // Shared BusLane.Core services
        services.AddSingleton<IVersionService>(_ => new VersionService(typeof(McpServerFactory).Assembly));
        services.AddSingleton<ISecretRedactor, SecretRedactor>();
        services.AddSingleton<IEncryptionService, EncryptionService>();
        services.AddSingleton<IPreferencesService, PreferencesService>();
        services.AddSingleton<IAppLockService, AppLockService>();
        services.AddSingleton<ILogSink, LogSink>();
        services.AddSingleton<IAzureAuthService, AzureAuthService>();
        services.AddSingleton<IAzureResourceService, AzureResourceService>();
        services.AddSingleton<IServiceBusOperationsFactory>(sp =>
        {
            var auth = sp.GetRequiredService<IAzureAuthService>();
            return new ServiceBusOperationsFactory(() => auth.ArmClient);
        });
        services.AddSingleton<IConnectionStorageService, ConnectionStorageService>();
        services.AddSingleton<ISavedMessageStore, SavedMessageStore>();
        services.AddSingleton<INamespaceTopologyService, NamespaceTopologyService>();
        services.AddSingleton<IScheduledMessageStore>(sp => new ScheduledMessageStore(
            sp.GetRequiredService<IEncryptionService>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IScheduledMessageManagementService, ScheduledMessageManagementService>();
        services.AddSingleton<ICorrelationMessageComparisonService, CorrelationMessageComparisonService>();
        services.AddSingleton<IReplayAuditStore, ReplayAuditStore>();
        services.AddSingleton<IReplayDelay, ReplayDelay>();
        services.AddSingleton<IMessageReplayService, MessageReplayService>();
        services.AddSingleton<INamespaceInboxScoringService, NamespaceInboxScoringService>();
        services.AddSingleton<INotificationChannel, WebhookNotificationChannel>();
        services.AddSingleton<IAlertService>(sp => new AlertService(
            notificationChannels: sp.GetServices<INotificationChannel>()));
        services.AddSingleton<IDiagnosticBundleService, DiagnosticBundleService>();
        services.AddSingleton<IMcpAuditLogService, McpAuditLogService>();

        // MCP server infrastructure
        services.AddSingleton<IDesktopBridgeClient, DesktopBridgeClient>();
        services.AddSingleton<IMcpConfirmationTokenService, McpConfirmationTokenService>();
        services.AddSingleton<IMcpPolicyGuard, McpPolicyGuard>();
        services.AddSingleton<IMcpEntityMetadataCache, McpEntityMetadataCache>();
        services.AddSingleton<IMcpConnectionResolver, McpConnectionResolver>();
        services.AddSingleton<IMcpMessageLeaseStore, McpMessageLeaseStore>();
        services.AddSingleton<McpToolExecutionContext>();

        // Tool, resource, and prompt classes
        foreach (var type in ToolTypes.Concat(ResourceTypes).Concat(PromptTypes))
        {
            services.AddSingleton(type);
        }
    }

    public static McpServerOptions CreateServerOptions(IServiceProvider serviceProvider)
    {
        var versionService = serviceProvider.GetService<IVersionService>();
        var version = versionService?.InformationalVersion ?? "1.0.0";

        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var toolType in ToolTypes)
        {
            var instance = serviceProvider.GetRequiredService(toolType);
            foreach (var method in toolType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var attr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attr == null)
                {
                    continue;
                }

                var desc = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
                var createOptions = new McpServerToolCreateOptions
                {
                    Services = serviceProvider,
                    Name = attr.Name,
                    Title = attr.Title,
                    Description = desc,
                    ReadOnly = attr.ReadOnly,
                    Destructive = attr.Destructive,
                    Idempotent = attr.Idempotent,
                    OpenWorld = attr.OpenWorld
                };

                var tool = method.IsStatic
                    ? McpServerTool.Create(method, target: null, createOptions)
                    : McpServerTool.Create(method, target: instance, createOptions);

                tools.Add(tool);
            }
        }

        var resources = new McpServerResourceCollection();
        foreach (var resourceType in ResourceTypes)
        {
            var instance = serviceProvider.GetRequiredService(resourceType);
            foreach (var method in resourceType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var attr = method.GetCustomAttribute<McpServerResourceAttribute>();
                if (attr == null)
                {
                    continue;
                }

                var desc = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
                var createOptions = new McpServerResourceCreateOptions
                {
                    Services = serviceProvider,
                    UriTemplate = attr.UriTemplate,
                    Name = attr.Name,
                    Title = attr.Title,
                    Description = desc,
                    MimeType = attr.MimeType
                };

                var resource = method.IsStatic
                    ? McpServerResource.Create(method, target: null, createOptions)
                    : McpServerResource.Create(method, target: instance, createOptions);

                resources.Add(resource);
            }
        }

        var prompts = new McpServerPrimitiveCollection<McpServerPrompt>();
        foreach (var promptType in PromptTypes)
        {
            var instance = serviceProvider.GetRequiredService(promptType);
            foreach (var method in promptType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var attr = method.GetCustomAttribute<McpServerPromptAttribute>();
                if (attr == null)
                {
                    continue;
                }

                var desc = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
                var createOptions = new McpServerPromptCreateOptions
                {
                    Services = serviceProvider,
                    Name = attr.Name,
                    Title = attr.Title,
                    Description = desc
                };

                var prompt = method.IsStatic
                    ? McpServerPrompt.Create(method, target: null, createOptions)
                    : McpServerPrompt.Create(method, target: instance, createOptions);

                prompts.Add(prompt);
            }
        }

        return new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = "buslane",
                Version = version
            },
            ServerInstructions = DefaultServerInstructions,
            ToolCollection = tools,
            ResourceCollection = resources,
            PromptCollection = prompts
        };
    }
}
