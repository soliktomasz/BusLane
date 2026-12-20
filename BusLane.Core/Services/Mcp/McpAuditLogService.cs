namespace BusLane.Services.Mcp;

using System.Text.Json;
using BusLane.Models.Mcp;
using BusLane.Services.Infrastructure;

/// <summary>
/// Persists and reads bounded MCP tool invocation audit records.
/// </summary>
public interface IMcpAuditLogService
{
    Task AppendAsync(McpAuditEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<McpAuditEntry>> ReadRecentAsync(int maxEntries = 200, CancellationToken ct = default);
    void Clear();
}

/// <summary>
/// JSONL-backed audit logger stored in <see cref="AppPaths.McpAudit"/> with secret redaction and bounded retention.
/// </summary>
public sealed class McpAuditLogService : IMcpAuditLogService
{
    private const int MaxRetainedEntries = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _path;
    private readonly ISecretRedactor _redactor;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public McpAuditLogService(string? path = null, ISecretRedactor? redactor = null)
    {
        _path = path ?? AppPaths.McpAudit;
        _redactor = redactor ?? SecretRedactor.Instance;
    }

    public async Task AppendAsync(McpAuditEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var sanitized = entry with
        {
            ParametersSummary = _redactor.RedactSecrets(entry.ParametersSummary),
            Details = _redactor.RedactSecrets(entry.Details)
        };

        await _gate.WaitAsync(ct);
        try
        {
            // Each AI client runs its own buslane-mcp and all of them write this file: lock across processes too.
            using var processLock = AtomicFile.OpenProcessLock($"{_path}.lock");

            var existingLines = File.Exists(_path)
                ? (await File.ReadAllLinesAsync(_path, ct)).Where(static l => !string.IsNullOrWhiteSpace(l)).ToList()
                : [];

            existingLines.Add(JsonSerializer.Serialize(sanitized, JsonOptions));

            if (existingLines.Count > MaxRetainedEntries)
            {
                existingLines = existingLines.Skip(existingLines.Count - MaxRetainedEntries).ToList();
            }

            var content = string.Join(Environment.NewLine, existingLines) + Environment.NewLine;
            await AppPaths.CreateSecureFileAsync(_path, content);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<McpAuditEntry>> ReadRecentAsync(int maxEntries = 200, CancellationToken ct = default)
    {
        if (maxEntries <= 0)
        {
            return [];
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            var lines = await File.ReadAllLinesAsync(_path, ct);
            var results = new List<McpAuditEntry>();
            for (var i = lines.Length - 1; i >= 0 && results.Count < maxEntries; i--)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var parsed = JsonSerializer.Deserialize<McpAuditEntry>(line, JsonOptions);
                    if (parsed != null)
                    {
                        results.Add(parsed);
                    }
                }
                catch
                {
                    // Skip malformed audit line rather than discarding healthy records.
                }
            }

            return results;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Clear()
    {
        _gate.Wait();
        try
        {
            using var processLock = AtomicFile.OpenProcessLock($"{_path}.lock");
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
