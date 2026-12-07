using System.Text.Json;
using NetGuardian.Core.Runtime;

namespace NetGuardian.Core.Optimization;

public sealed class OptimizationComparisonStore
{
    internal const string FileName = "optimization-snapshots.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public OptimizationComparisonStore(string? path = null)
    {
        Path = System.IO.Path.GetFullPath(path ?? System.IO.Path.Combine(GuardianPaths.DefaultDirectory, FileName));
    }

    public string Path { get; }

    public OptimizationSnapshots Load()
    {
        try
        {
            using var stream = File.Open(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<OptimizationSnapshots>(stream, JsonOptions) ?? new();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save(OptimizationSnapshots snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tempPath = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, snapshots, JsonOptions);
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
