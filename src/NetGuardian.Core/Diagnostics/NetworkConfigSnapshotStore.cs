using System.Text.Json;
using NetGuardian.Core.Runtime;

namespace NetGuardian.Core.Diagnostics;

/// <summary>网络配置基准与历史快照持久化存储（原子写入，保留 1 份固定基准 + 最多 10 份历史快照）。</summary>
public sealed class NetworkConfigSnapshotStore
{
    internal const string FileName = "network-config-snapshots.json";
    public const int MaxHistoryCount = 10;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public NetworkConfigSnapshotStore(string? path = null)
    {
        Path = System.IO.Path.GetFullPath(path ?? System.IO.Path.Combine(GuardianPaths.DefaultDirectory, FileName));
    }

    public string Path { get; }

    public NetworkConfigSnapshotCollection Load()
    {
        try
        {
            using var stream = File.Open(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var loaded = JsonSerializer.Deserialize<NetworkConfigSnapshotCollection>(stream, JsonOptions);
            if (loaded is null) return new();
            loaded.History = (loaded.History ?? [])
                .Where(item => item is not null)
                .OrderByDescending(item => item.CapturedAtUtc)
                .Take(MaxHistoryCount)
                .ToList();
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public NetworkConfigSnapshotCollection SavePinnedBaseline(NetworkConfigSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var collection = Load();
        collection.PinnedBaseline = snapshot with { IsPinnedBaseline = true };
        Save(collection);
        return collection;
    }

    public NetworkConfigSnapshotCollection AppendHistory(NetworkConfigSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var collection = Load();
        collection.History.Insert(0, snapshot with { IsPinnedBaseline = false });
        collection.History = collection.History
            .OrderByDescending(item => item.CapturedAtUtc)
            .Take(MaxHistoryCount)
            .ToList();
        Save(collection);
        return collection;
    }

    public NetworkConfigSnapshotCollection ClearHistoryKeepPinned()
    {
        var collection = Load();
        collection.History.Clear();
        Save(collection);
        return collection;
    }

    public void Save(NetworkConfigSnapshotCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tempPath = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, collection, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
