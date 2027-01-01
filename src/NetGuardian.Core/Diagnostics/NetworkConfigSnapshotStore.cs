using System.Text.Json;
using NetGuardian.Core.Runtime;

namespace NetGuardian.Core.Diagnostics;

public sealed record SnapshotLoadResult(
    NetworkConfigSnapshotCollection Collection,
    bool Succeeded,
    bool FileExists,
    string? Error = null);

public sealed class SnapshotChangedException(NetworkConfigSnapshotCollection current) : InvalidOperationException
{
    public NetworkConfigSnapshotCollection Current { get; } = current;
}

/// <summary>网络配置基准与历史快照持久化存储（带跨进程锁、损坏保护及原子写入，保留 1 份固定基准 + 最多 10 份历史快照）。</summary>
public sealed class NetworkConfigSnapshotStore
{
    internal const string FileName = "network-config-snapshots.json";
    public const int MaxHistoryCount = 10;

    private readonly object _syncRoot = new();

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

    public SnapshotLoadResult LoadDetailed()
    {
        lock (_syncRoot)
        {
            return LoadInternal();
        }
    }

    public NetworkConfigSnapshotCollection Load() => LoadDetailed().Collection;

    public NetworkConfigSnapshotCollection SavePinnedBaseline(NetworkConfigSnapshot snapshot, NetworkConfigSnapshotCollection? expected = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Mutate(collection => collection.PinnedBaseline = snapshot with { IsPinnedBaseline = true }, expected);
    }

    public NetworkConfigSnapshotCollection AppendHistory(NetworkConfigSnapshot snapshot, NetworkConfigSnapshotCollection? expected = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Mutate(collection =>
        {
            collection.History.Insert(0, snapshot with { IsPinnedBaseline = false });
            collection.History = collection.History
                .OrderByDescending(item => item.CapturedAtUtc)
                .Take(MaxHistoryCount)
                .ToList();
        }, expected);
    }

    public NetworkConfigSnapshotCollection ClearHistoryKeepPinned(NetworkConfigSnapshotCollection? expected = null) =>
        Mutate(collection => collection.History.Clear(), expected);

    public void Save(NetworkConfigSnapshotCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        lock (_syncRoot)
        {
            using var lease = AtomicStateFile.Acquire(Path);
            WriteUnlocked(collection);
        }
    }

    private NetworkConfigSnapshotCollection Mutate(Action<NetworkConfigSnapshotCollection> updater, NetworkConfigSnapshotCollection? expected)
    {
        lock (_syncRoot)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            using var lease = AtomicStateFile.Acquire(Path);
            var loaded = LoadInternal();
            if (loaded.FileExists && !loaded.Succeeded)
            {
                throw new InvalidOperationException(
                    $"现有快照文件无法读取或已损坏，已阻止覆盖以保护原有基准和历史（{loaded.Error}）。请检查或备份后手动移走：{Path}");
            }

            // 在同一把跨进程锁下核对确认时的对象，防止采集或确认期间另一窗口更新快照。
            if (expected is not null &&
                (expected.PinnedBaseline?.SnapshotId != loaded.Collection.PinnedBaseline?.SnapshotId ||
                 !expected.History.Select(h => h.SnapshotId).SequenceEqual(loaded.Collection.History.Select(h => h.SnapshotId))))
            {
                throw new SnapshotChangedException(loaded.Collection);
            }

            updater(loaded.Collection);
            WriteUnlocked(loaded.Collection);
            return loaded.Collection;
        }
    }

    private SnapshotLoadResult LoadInternal()
    {
        if (!File.Exists(Path))
        {
            return new SnapshotLoadResult(new NetworkConfigSnapshotCollection(), true, false);
        }

        try
        {
            using var stream = File.Open(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var loaded = JsonSerializer.Deserialize<NetworkConfigSnapshotCollection>(stream, JsonOptions);
            if (loaded is null)
            {
                return new SnapshotLoadResult(new NetworkConfigSnapshotCollection(), false, true, "快照文件为空或根节点无效。");
            }

            loaded.History = (loaded.History ?? [])
                .Where(item => item is not null)
                .OrderByDescending(item => item.CapturedAtUtc)
                .Take(MaxHistoryCount)
                .ToList();
            return new SnapshotLoadResult(loaded, true, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SnapshotLoadResult(new NetworkConfigSnapshotCollection(), false, true, ex.Message);
        }
    }

    private void WriteUnlocked(NetworkConfigSnapshotCollection collection)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tempPath = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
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
