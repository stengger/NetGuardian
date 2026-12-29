using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace NetGuardian.Core.PeerDiagnostics;

public sealed class ExperimentLimitException : IOException;

public static class BaselinePolicy
{
    public const int MaximumPinned = 8;
    public const int Capacity = 64;

    public static bool Visible(DateTimeOffset last, DateTimeOffset now, bool pinned) =>
        last <= now && (pinned || now - last < TimeSpan.FromDays(7));
}

// 多个视图和只读查询可以各持一个实例。目录内的独占写入文件同时防止跨进程丢失更新。
public sealed class ExperimentStore(string directory, Func<DateTimeOffset>? clock = null)
{
    private sealed record FileData(int Schema, ExperimentSummary[] Rows);
    private static readonly object Gate = new();
    private readonly DirectoryInfo _folder = new(Path.GetFullPath(directory));
    private static readonly JsonSerializerOptions Json = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        // 旧版也写出空值与零。拒绝缺列，防止反序列化时把漏项补成零，再覆盖原文件。
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Kind != JsonTypeInfoKind.Object) return;
            foreach (var property in type.Properties.ToArray())
            {
                if (property.Set == null) type.Properties.Remove(property);
                else if (property.Name != nameof(ExperimentSummary.Pinned) &&
                    property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute),false)
                        .OfType<JsonIgnoreAttribute>().Any(a => a.Condition == JsonIgnoreCondition.WhenWritingNull) != true)
                    property.IsRequired = true;
            }
        });
        return new()
        {
            MaxDepth = 10, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = resolver
        };
    }
    private const int MaxBytes = 256 * 1024;
    private const string Name = "experiments-v1.json";
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    internal Action? BeforeReplace { get; init; }
    internal Action? BeforeVerify { get; init; }

    private FileInfo Checked(string name = Name)
    {
        for (var d = _folder; d != null; d = d.Parent)
        {
            d.Refresh();
            if (d.LinkTarget != null || d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        }
        var file = new FileInfo(Path.Combine(_folder.FullName, name));
        if (file.LinkTarget != null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        return file;
    }

    private static byte[] Bytes(FileInfo file)
    {
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is < 1 or > MaxBytes) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException();
                Unique(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Unique(item);
    }

    private static ExperimentSummary[] Decode(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes,new JsonDocumentOptions { MaxDepth=10 });
        Unique(document.RootElement);
        FileData? data;
        try { data = document.Deserialize<FileData>(Json); }
        catch (JsonException e) { throw new InvalidDataException("实验摘要字段不完整或无效。",e); }
        if (data is not { Schema:1 or 2 or 3, Rows.Length: <= BaselinePolicy.Capacity } ||
            data.Rows.Any(r => r is not { Valid:true }) ||
            data.Rows.Count(r => r.Pinned) > BaselinePolicy.MaximumPinned ||
            data.Rows.Any(r => r.Stream != null) != (data.Schema == 3) ||
            data.Rows.DistinctBy(r => r.Id).Count() != data.Rows.Length) throw new InvalidDataException();
        foreach (var row in document.RootElement.GetProperty("Rows").EnumerateArray())
        {
            if (row.TryGetProperty("Pinned",out _) != (data.Schema >= 2) ||
                data.Schema < 3 && row.TryGetProperty("Stream",out _) ||
                data.Schema == 1 && (row.TryGetProperty("Wireless",out _) ||
                    row.GetProperty("Labels").TryGetProperty("Settings",out _)))
                throw new InvalidDataException();
        }
        return data.Rows;
    }

    public ExperimentSummary[] Read()
    {
        lock (Gate)
        {
            var file = Checked();
            if (!file.Exists) return [];
            var rows = Decode(Bytes(file));
            var now = Now;
            return rows.Where(r => r.Visible(now)).OrderByDescending(r => r.Pinned).ToArray();
        }
    }

    public void Save(ExperimentSummary item)
    {
        Change((rows,now) =>
        {
            if (item.Pinned || !item.Valid || !item.Visible(now) ||
                item.Stream != null && !item.Stream.CanAttach(item,now)) throw new InvalidDataException();
            if (rows.Find(r => r.Id == item.Id) is { } existing)
            {
                if (existing != item) throw new InvalidDataException();
                return;
            }
            rows.Insert(0,item);
            if (rows.Count > BaselinePolicy.Capacity)
            {
                var oldest = rows.FindLastIndex(r => !r.Pinned);
                // 已有手动录入或正在录入时，提示用户选择要删除的内容，不能悄悄覆盖。
                if (item.Stream != null || rows[oldest].Stream != null) throw new ExperimentLimitException();
                rows.RemoveAt(oldest);
            }
        });
    }

    public void SetPinned(Guid id, bool pinned, bool allowExpiredRemoval = true) =>
        Change((rows,now) =>
        {
            var index = Find(rows,id);
            var item = rows[index];
            if (item.Pinned == pinned) return;
            if (pinned && rows.Count(r => r.Pinned) >= BaselinePolicy.MaximumPinned)
                throw new InvalidDataException();
            if (!pinned && item.Expires <= now)
            {
                if (!allowExpiredRemoval) throw new InvalidDataException();
                rows.RemoveAt(index);
            }
            else rows[index] = item with { Pinned=pinned };
        });

    public void Delete(Guid id) => Change((rows,_) => rows.RemoveAt(Find(rows,id)));

    private static int Find(List<ExperimentSummary> rows, Guid id)
    {
        int index = rows.FindIndex(r => r.Id == id);
        return index >= 0 ? index : throw new InvalidDataException();
    }

    private void Change(Action<List<ExperimentSummary>,DateTimeOffset> update)
    {
        lock (Gate)
        {
            Checked();
            _folder.Create();
            using var writer = new FileStream(Checked(Name+".lock").FullName,FileMode.CreateNew,
                FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
            var file = Checked();
            byte[]? previous = file.Exists ? Bytes(file) : null;
            var current = previous == null ? [] : Decode(previous);
            var now = Now;
            // 回拨时未来摘要暂不可见，不能趁机清除或替换它。
            if (current.Any(r => r.Last > now)) throw new InvalidDataException();
            var rows = current.Where(r => r.Visible(now)).ToList();
            update(rows,now);
            var proposed = rows.OrderByDescending(r => r.Pinned).ToArray();
            int schema = proposed.Any(r => r.Stream != null) ? 3 : 2;
            var json = JsonSerializer.SerializeToUtf8Bytes(new FileData(schema,proposed),Json);
            if (json.Length > MaxBytes) throw new ExperimentLimitException();
            if (!Decode(json).SequenceEqual(proposed)) throw new InvalidDataException();
            Replace(file,previous,json,proposed);
        }
    }

    private void Replace(FileInfo file, byte[]? previous, byte[] bytes, ExperimentSummary[] proposed)
    {
        var name = Guid.NewGuid().ToString("N");
        var temp = Checked(name+".tmp").FullName;
        var backup = Checked(name+".rollback").FullName;
        bool created = false, backedUp = false, committed = false, keepBackup = false;
        try
        {
            Flush(temp,bytes,ref created);
            if (previous != null)
            {
                // 先保留经核对的原始文件。只在新摘要回读通过或已恢复后清除，避免额外留存已删除数据。
                Flush(backup,previous,ref backedUp);
                if (!Bytes(Checked(name+".rollback")).SequenceEqual(previous)) throw new IOException();
            }
            BeforeReplace?.Invoke();
            var current = Checked();
            if (previous == null ? current.Exists : !current.Exists || !Bytes(current).SequenceEqual(previous))
                throw new IOException();
            File.Move(temp,file.FullName,previous != null);
            created = false;
            committed = true;
            BeforeVerify?.Invoke();
            var actual = Bytes(Checked());
            if (!actual.SequenceEqual(bytes) || !Decode(actual).SequenceEqual(proposed)) throw new IOException();
        }
        catch
        {
            if (committed)
            {
                keepBackup = true;
                Checked();
                if (previous == null) File.Delete(file.FullName);
                else
                {
                    if (!Bytes(Checked(name+".rollback")).SequenceEqual(previous)) throw new IOException();
                    File.Move(backup,file.FullName,true);
                    backedUp = false;
                    if (!Bytes(Checked()).SequenceEqual(previous)) throw new IOException();
                }
                keepBackup = false;
            }
            throw;
        }
        finally
        {
            if (created) File.Delete(temp);
            if (backedUp && !keepBackup) File.Delete(backup);
        }
    }

    private static void Flush(string path,byte[] contents,ref bool created)
    {
        using var stream = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        created = true;
        stream.Write(contents);
        stream.Flush(true);
    }
}
