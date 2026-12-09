using System.IO.Compression;
using System.Text.Json;

namespace Rdc.Agent.Core;

/// <summary>
/// Heartbeats that could not be sent, kept for at most 24 h in one gzip file and flushed on reconnect.
/// ponytail: rewrites the whole file per change; fine for ≤ 288 entries (24 h at 5 min). Not for bulk data.
/// </summary>
public sealed class HeartbeatQueue(string path, TimeProvider clock)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    private readonly Lock _lock = new();

    public void Enqueue(HeartbeatPayload hb)
    {
        lock (_lock) Write([.. Read(), hb]);
    }

    /// <summary>Entries younger than 24 h, oldest first.</summary>
    public IReadOnlyList<HeartbeatPayload> Peek()
    {
        lock (_lock) return Read();
    }

    /// <summary>Removes entries the backend accepted (by agent clock), keeping anything queued meanwhile.</summary>
    public void Remove(IReadOnlyCollection<HeartbeatPayload> sent)
    {
        lock (_lock)
        {
            var keys = sent.Select(s => s.AgentClock).ToHashSet();
            Write(Read().Where(h => !keys.Contains(h.AgentClock)).ToList());
        }
    }

    private List<HeartbeatPayload> Read()
    {
        if (!File.Exists(path)) return [];
        try
        {
            using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            var all = JsonSerializer.Deserialize<List<HeartbeatPayload>>(gz, Wire.Json) ?? [];
            var cutoff = clock.GetUtcNow() - MaxAge;
            return all.Where(h => h.AgentClock >= cutoff).OrderBy(h => h.AgentClock).ToList();
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or IOException)
        {
            return []; // corrupt queue: drop it rather than crash the service
        }
    }

    private void Write(List<HeartbeatPayload> items)
    {
        var cutoff = clock.GetUtcNow() - MaxAge;
        items = items.Where(h => h.AgentClock >= cutoff).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        using (var gz = new GZipStream(File.Create(tmp), CompressionLevel.SmallestSize))
            JsonSerializer.Serialize(gz, items, Wire.Json);
        File.Move(tmp, path, overwrite: true);
    }
}
