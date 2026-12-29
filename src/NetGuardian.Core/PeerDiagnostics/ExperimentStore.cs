using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetGuardian.Core.PeerDiagnostics;

// 独立保存用户主动标注的摘要。固定名称、类型和体积，不读写原始会话。
public sealed class ExperimentStore(string directory, Func<DateTimeOffset>? clock = null)
{
    private sealed record FileData(int Schema, ExperimentSummary[] Rows);
    private readonly DirectoryInfo _folder = new(Path.GetFullPath(directory));
    private readonly object _gate = new();
    private readonly JsonSerializerOptions _json = new()
    {
        MaxDepth = 10, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        IgnoreReadOnlyProperties = true
    };
    private const int Capacity = 256 * 1024;
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    private FileInfo PathChecked()
    {
        for (var d = _folder; d != null; d = d.Parent)
        {
            d.Refresh();
            if (d.LinkTarget != null || d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        }
        var file = new FileInfo(Path.Combine(_folder.FullName, "experiments-v1.json"));
        if (file.LinkTarget != null || file.Exists && (file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Length is < 1 or > Capacity)) throw new InvalidDataException();
        return file;
    }

    public ExperimentSummary[] Read()
    {
        lock (_gate)
        {
            var file = PathChecked();
            if (!file.Exists) return [];
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > Capacity) throw new InvalidDataException();
            var data = JsonSerializer.Deserialize<FileData>(stream, _json);
            if (data is not { Schema: 1 or 2, Rows.Length: <= 64 } || data.Rows.Any(r => r is not { Valid: true }) ||
                data.Schema == 1 && data.Rows.Any(r => r.Labels.Settings != null || r.Wireless != null) ||
                data.Rows.DistinctBy(r => r.Id).Count() != data.Rows.Length) throw new InvalidDataException();
            var now = Now;
            return data.Rows.Where(r => r.Expires > now && r.Last <= now).ToArray();
        }
    }

    public void Save(ExperimentSummary item)
    {
        lock (_gate)
        {
            if (!item.Valid || item.Expires <= Now || item.Last > Now) throw new InvalidDataException();
            var rows = Read().Where(row => row.Id != item.Id).Prepend(item).Take(64).ToArray();
            var json = JsonSerializer.SerializeToUtf8Bytes(new FileData(2, rows), _json);
            if (json.Length > Capacity) throw new InvalidDataException();
            var file = PathChecked();
            _folder.Create();
            var temp = Path.Combine(_folder.FullName, Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    output.Write(json);
                    output.Flush(true);
                }
                File.Move(temp, file.FullName, true);
                if (Read().FirstOrDefault() != item) throw new IOException();
            }
            finally { if (created && File.Exists(temp)) File.Delete(temp); }
        }
    }
}
