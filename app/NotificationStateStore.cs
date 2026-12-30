using System.IO;
using System.Text.Json;

namespace DshLights;

/// <summary>
/// The strip's durable notification state. The plugin owns live Sessions, but an
/// unread lane belongs to the human: it survives a quiet Host, a missing snapshot,
/// and a restart until the human successfully opens it.
/// </summary>
internal sealed class NotificationStateStore
{
    internal sealed record Lane(
        string Id,
        string Title,
        string State,
        long Since,
        long FirstSeen);

    internal sealed record Acknowledgement(string Id, string Key, long AtMs);

    internal sealed record Snapshot(
        List<Lane> Unread,
        List<Acknowledgement> Acked);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string _path;
    private string _lastJson = "";
    private bool _loadFailed;

    public bool CanSave => !_loadFailed;
    public string LoadError { get; private set; } = "";

    public NotificationStateStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "notifications.json");
    }

    public Snapshot Load()
    {
        _loadFailed = false;
        LoadError = "";
        try
        {
            if (!File.Exists(_path)) return Empty();
            var json = File.ReadAllText(_path);
            var snapshot = JsonSerializer.Deserialize<Snapshot>(json, JsonOptions);
            if (snapshot is null || snapshot.Unread is null || snapshot.Acked is null)
            {
                throw new JsonException("notification file has no valid unread/acked arrays");
            }
            _lastJson = json;
            if (snapshot.Unread.Any(lane =>
                    lane is null
                    || string.IsNullOrWhiteSpace(lane.Id)
                    || lane.State is not ("done" or "error" or "waiting")))
            {
                throw new JsonException("notification file contains an invalid unread lane");
            }
            if (snapshot.Acked.Any(item =>
                    item is null
                    || string.IsNullOrWhiteSpace(item.Id)
                    || string.IsNullOrWhiteSpace(item.Key)))
            {
                throw new JsonException("notification file contains an invalid acknowledgement");
            }
            return snapshot;
        }
        catch (Exception error)
        {
            // Corrupt or temporarily unreadable data must never be replaced by an
            // empty snapshot. Keep the file untouched and disable saves this run.
            _loadFailed = true;
            LoadError = error.Message;
            return Empty();
        }
    }

    public void Save(IEnumerable<Lane> unread, IEnumerable<Acknowledgement> acked)
    {
        if (_loadFailed) return;
        try
        {
            var snapshot = new Snapshot(
                unread.OrderBy(lane => lane.FirstSeen).ToList(),
                acked.OrderBy(item => item.Id, StringComparer.Ordinal).ToList());
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            if (json == _lastJson) return;

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, _path, overwrite: true);
            _lastJson = json;
        }
        catch
        {
            // A read-only profile still keeps the current in-memory unread lanes.
        }
    }

    private static Snapshot Empty() => new(new List<Lane>(), new List<Acknowledgement>());
}
