using System;
using System.IO;
using System.Text.Json;

namespace NetGuardian.App.Updates;

internal sealed record PendingReleaseNotes(string Version, string Notes, DateTimeOffset SavedAtUtc);

internal sealed class PendingReleaseNotesStore(string root, Func<string> prepareRoot,
    Action<FileSystemInfo> assertProtected, Func<FileInfo, FileStream> createProtectedFile)
{
    private readonly string _path = Path.Combine(root, "pending-release-notes.json");

    public PendingReleaseNotesStore(UpdateStorage storage)
        : this(storage.Root, storage.PrepareRoot, UpdateStorage.AssertProtected, UpdateStorage.CreatePartial)
    {
    }

    public void Save(PendingReleaseNotes notes)
    {
        prepareRoot();
        AssertExistingFileProtected();
        var temporary = new FileInfo(_path + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = createProtectedFile(temporary))
            {
                JsonSerializer.Serialize(stream, notes);
                stream.Flush(flushToDisk: true);
            }
            assertProtected(temporary);
            File.Move(temporary.FullName, _path, overwrite: true);
        }
        finally { File.Delete(temporary.FullName); }
    }

    public PendingReleaseNotes? TryLoad()
    {
        if (!File.Exists(_path)) return null;
        prepareRoot();
        assertProtected(new FileInfo(_path));
        using var stream = File.OpenRead(_path);
        var notes = JsonSerializer.Deserialize<PendingReleaseNotes>(stream);
        if (notes is null || !Version.TryParse(notes.Version, out _) || notes.Notes is null)
            throw new JsonException("待展示更新日志记录无效。");
        return notes;
    }

    public void Clear()
    {
        if (!File.Exists(_path)) return;
        prepareRoot();
        assertProtected(new FileInfo(_path));
        File.Delete(_path);
    }

    private void AssertExistingFileProtected()
    {
        if (File.Exists(_path)) assertProtected(new FileInfo(_path));
    }
}
