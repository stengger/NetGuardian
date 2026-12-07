using System.Collections.Concurrent;
using System.Text.Json;
using NetGuardian.Core.Runtime;

namespace NetGuardian.Core.Optimization;

public sealed record AdapterTuningBackupEntry(string AdapterName, string RegistryKeyword, string OriginalRegistryValue,
    string? OriginalDisplayValue, string DisplayName, DateTimeOffset SavedAt);

public sealed class AdapterTuningBackupStore
{
    internal const string FileName = "adapter-tuning-backup.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> OperationGates = new(StringComparer.OrdinalIgnoreCase);

    public AdapterTuningBackupStore(string? path = null)
    {
        Path = System.IO.Path.GetFullPath(path ?? System.IO.Path.Combine(GuardianPaths.DefaultDirectory, FileName));
        OperationGate = OperationGates.GetOrAdd(Path, _ => new SemaphoreSlim(1));
    }

    public string Path { get; }
    internal SemaphoreSlim OperationGate { get; }

    public IReadOnlyList<AdapterTuningBackupEntry> Load()
    {
        try
        {
            using var stream = File.Open(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entries = JsonSerializer.Deserialize<List<AdapterTuningBackupEntry>>(stream, JsonOptions);
            if (entries is null || entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.AdapterName) ||
                string.IsNullOrWhiteSpace(entry.RegistryKeyword) || string.IsNullOrWhiteSpace(entry.OriginalRegistryValue) ||
                string.IsNullOrWhiteSpace(entry.DisplayName) || entry.SavedAt == default))
                throw new JsonException("网卡调优备份包含缺失或无效的原始值。");
            return entries.AsReadOnly();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    internal void SaveOriginal(AdapterTuningBackupEntry entry)
    {
        var entries = Load();
        if (!entries.Any(item => Matches(item, entry.AdapterName, entry.RegistryKeyword)))
            Save(entries.Append(entry).ToArray());
    }

    internal void Remove(AdapterTuningBackupEntry entry) =>
        Save(Load().Where(item => !Matches(item, entry.AdapterName, entry.RegistryKeyword)).ToArray());

    internal static bool Matches(AdapterTuningBackupEntry entry, string adapterName, string registryKeyword) =>
        string.Equals(entry.AdapterName, adapterName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entry.RegistryKeyword, registryKeyword, StringComparison.OrdinalIgnoreCase);

    private void Save(IReadOnlyList<AdapterTuningBackupEntry> entries)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tempPath = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, entries, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, Path, overwrite: true);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }
}
