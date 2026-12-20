using System.Text.Json;
using Microsoft.Extensions.Options;

namespace LocalCloud.Server;

public record ReceivedRecord(
    long Sequence,
    DateTimeOffset ReceivedAt,
    string Kind,
    string Endpoint,
    string? RemoteAddress,
    JsonElement Payload,
    string? DeviceId = null);

/// <summary>
/// Keeps the logs/events posted by devices: a bounded in-memory window for querying,
/// plus an append-only JSON Lines file per kind in the data directory.
/// </summary>
public class RecordStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedList<ReceivedRecord>> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxRecords;
    private readonly string _dataDirectory;
    private long _sequence;

    public RecordStore(IOptions<LocalCloudOptions> options)
    {
        _maxRecords = Math.Max(1, options.Value.MaxRecords);
        _dataDirectory = options.Value.DataDirectory;
        Directory.CreateDirectory(_dataDirectory);
        LoadExisting();
    }

    /// <summary>Reloads the newest records from the .jsonl files so history survives restarts.</summary>
    private void LoadExisting()
    {
        foreach (var path in Directory.EnumerateFiles(_dataDirectory, "*.jsonl"))
        {
            var kind = Path.GetFileNameWithoutExtension(path);
            var list = new LinkedList<ReceivedRecord>();
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var record = JsonSerializer.Deserialize<ReceivedRecord>(line);
                    if (record == null) continue;
                    list.AddLast(record);
                    if (list.Count > _maxRecords) list.RemoveFirst();
                    _sequence = Math.Max(_sequence, record.Sequence);
                }
                catch (JsonException)
                {
                    // skip a partially written line
                }
            }
            _records[kind] = list;
        }
    }

    public IReadOnlyList<ReceivedRecord> Add(string kind, string endpoint, string? remoteAddress, IEnumerable<JsonElement> payloads, string? deviceId = null)
    {
        var added = new List<ReceivedRecord>();
        lock (_lock)
        {
            if (!_records.TryGetValue(kind, out var list))
            {
                list = new LinkedList<ReceivedRecord>();
                _records[kind] = list;
            }

            foreach (var payload in payloads)
            {
                var record = new ReceivedRecord(++_sequence, DateTimeOffset.UtcNow, kind, endpoint, remoteAddress, payload.Clone(), deviceId);
                list.AddLast(record);
                while (list.Count > _maxRecords)
                {
                    list.RemoveFirst();
                }
                added.Add(record);
            }

            var path = Path.Combine(_dataDirectory, $"{kind}.jsonl");
            File.AppendAllLines(path, added.Select(r => JsonSerializer.Serialize(r)));
        }
        return added;
    }

    public IReadOnlyList<ReceivedRecord> Get(string kind, long since, int limit)
    {
        lock (_lock)
        {
            if (!_records.TryGetValue(kind, out var list))
            {
                return Array.Empty<ReceivedRecord>();
            }
            return list.Where(r => r.Sequence > since).Take(Math.Max(1, limit)).ToList();
        }
    }

    public object Stats()
    {
        lock (_lock)
        {
            return new
            {
                lastSequence = _sequence,
                counts = _records.ToDictionary(kv => kv.Key, kv => kv.Value.Count)
            };
        }
    }

    /// <summary>
    /// Clears logs and events. Their .jsonl files are renamed to *.jsonl.{timestamp} rather than
    /// deleted. Publish history is kept.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            foreach (var kind in _records.Keys.Where(k => k != "publishes").ToList())
            {
                _records.Remove(kind);
                var path = Path.Combine(_dataDirectory, $"{kind}.jsonl");
                if (File.Exists(path))
                {
                    File.Move(path, $"{path}.{stamp}", overwrite: true);
                }
            }
        }
    }
}
