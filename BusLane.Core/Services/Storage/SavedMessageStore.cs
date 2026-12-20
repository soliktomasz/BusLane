namespace BusLane.Services.Storage;

using BusLane.Models;
using BusLane.Services.Infrastructure;
using static BusLane.Services.Infrastructure.SafeJsonSerializer;

/// <summary>
/// Persists and loads saved message templates shared between the BusLane UI and MCP server.
/// </summary>
public interface ISavedMessageStore
{
    IReadOnlyList<SavedMessage> Load();
    void Save(IEnumerable<SavedMessage> messages);
    Task<IReadOnlyList<SavedMessage>> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(IEnumerable<SavedMessage> messages, CancellationToken ct = default);
}

/// <summary>
/// JSON-backed store for BusLane saved message templates (<c>saved_messages.json</c>).
/// </summary>
public sealed class SavedMessageStore : ISavedMessageStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public SavedMessageStore(string? path = null)
    {
        _path = path ?? AppPaths.SavedMessages;
    }

    public IReadOnlyList<SavedMessage> Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            try
            {
                var json = File.ReadAllText(_path);
                var messages = Deserialize<List<SavedMessage>>(json);
                return messages?
                    .OrderByDescending(m => m.CreatedAt)
                    .ToList() ?? [];
            }
            catch
            {
                AtomicFile.PreserveUnreadable(_path);
                return [];
            }
        }
    }

    public void Save(IEnumerable<SavedMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        lock (_gate)
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = Serialize(messages.ToList());
            AppPaths.CreateSecureFile(_path, json);
        }
    }

    public Task<IReadOnlyList<SavedMessage>> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.Run(Load, ct);
    }

    public Task SaveAsync(IEnumerable<SavedMessage> messages, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var materialized = messages.ToList();
        return Task.Run(() => Save(materialized), ct);
    }
}
