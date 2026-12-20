namespace BusLane.Services.Infrastructure;

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

/// <summary>
/// Centralized application paths for data storage.
/// Eliminates repeated path construction across services.
/// </summary>
internal static class AppPaths
{
    private static readonly string AppDataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BusLane"
    );

    /// <summary>
    /// Creates a file with secure permissions (owner read/write only).
    /// Uses 0o600 permissions on Unix and restrictive ACLs on Windows.
    /// </summary>
    /// <param name="path">The full path to the file to create.</param>
    /// <param name="content">The content to write to the file.</param>
    public static void CreateSecureFile(string path, string content)
    {
        AtomicFile.WriteAllText(path, content, static (temporaryPath, temporaryContent) =>
        {
            if (OperatingSystem.IsWindows())
            {
                CreateSecureFileWindows(temporaryPath, temporaryContent);
            }
            else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                CreateSecureFileUnix(temporaryPath, temporaryContent);
            }
            else
            {
                File.WriteAllText(temporaryPath, temporaryContent);
            }
        });
    }

    /// <summary>
    /// Creates a file with secure permissions (owner read/write only) on a background thread.
    /// </summary>
    /// <param name="path">The full path to the file to create.</param>
    /// <param name="content">The content to write to the file.</param>
    public static Task CreateSecureFileAsync(string path, string content)
    {
        return Task.Run(() => CreateSecureFile(path, content));
    }

    [SupportedOSPlatform("windows")]
    private static void CreateSecureFileWindows(string path, string content)
    {
        // Restrictive ACL - only the current user has access
        var fileSecurity = new FileSecurity();

        // Remove all inherited permissions
        fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        // Add full control for the current user only
        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser != null)
        {
            var userRule = new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                AccessControlType.Allow);
            fileSecurity.SetAccessRule(userRule);
        }

        // Create the file with the ACL so its content is never readable by other users, even briefly.
        using var stream = new FileInfo(path).Create(
            FileMode.Create, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, fileSecurity);
        using var writer = new StreamWriter(stream);
        writer.Write(content);
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macOS")]
    private static void CreateSecureFileUnix(string path, string content)
    {
        // Create the file as 0600 so its content is never readable by other users, even briefly.
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        using var writer = new StreamWriter(stream);
        writer.Write(content);
    }

    /// <summary>
    /// Path to the alert rules configuration file.
    /// </summary>
    public static string AlertRules => Path.Combine(AppDataFolder, "alert-rules.json");

    /// <summary>
    /// Path to the notification settings file.
    /// </summary>
    public static string NotificationSettings => Path.Combine(AppDataFolder, "notification-settings.json");

    /// <summary>
    /// Path to the user preferences file.
    /// </summary>
    public static string Preferences => Path.Combine(AppDataFolder, "preferences.json");

    /// <summary>
    /// Path to the saved connections file.
    /// </summary>
    public static string Connections => Path.Combine(AppDataFolder, "connections.json");

    /// <summary>
    /// Path to the encryption key of older releases. The random key in use now is stored next to it as encryption.v2.key.
    /// </summary>
    public static string EncryptionKey => Path.Combine(AppDataFolder, "encryption.key");

    /// <summary>
    /// Path to the persisted app lock file.
    /// </summary>
    public static string AppLock => Path.Combine(AppDataFolder, "app-lock.json");

    /// <summary>
    /// Path to the alert history file.
    /// </summary>
    public static string AlertHistory => Path.Combine(AppDataFolder, "alert-history.json");

    /// <summary>
    /// Path to the namespace inbox review state file.
    /// </summary>
    public static string NamespaceInboxReviews => Path.Combine(AppDataFolder, "namespace-inbox-reviews.json");

    /// <summary>
    /// Path to the local index of messages scheduled through BusLane.
    /// </summary>
    public static string ScheduledMessages => Path.Combine(AppDataFolder, "scheduled-messages.json");

    /// <summary>
    /// Path to the local message replay audit history.
    /// </summary>
    public static string ReplayAudit => Path.Combine(AppDataFolder, "replay-audit.json");

    /// <summary>
    /// Directory used for diagnostic bundle exports.
    /// </summary>
    public static string DiagnosticBundles => Path.Combine(AppDataFolder, "diagnostics");

    /// <summary>
    /// Path to the saved message templates file.
    /// </summary>
    public static string SavedMessages => Path.Combine(AppDataFolder, "saved_messages.json");

    /// <summary>
    /// Path to the MCP tool invocation audit log file.
    /// </summary>
    public static string McpAudit => Path.Combine(AppDataFolder, "mcp-audit.jsonl");

    /// <summary>
    /// Path to the MCP desktop bridge runtime discovery file.
    /// </summary>
    public static string McpRuntime => Path.Combine(AppDataFolder, "mcp-runtime.json");

    /// <summary>
    /// Ensures the application data directory exists.
    /// </summary>
    public static void EnsureDirectoryExists()
    {
        if (!Directory.Exists(AppDataFolder))
        {
            Directory.CreateDirectory(AppDataFolder);
        }
    }

    /// <summary>
    /// Gets the directory path for the application data folder.
    /// </summary>
    public static string DataFolder => AppDataFolder;
}
