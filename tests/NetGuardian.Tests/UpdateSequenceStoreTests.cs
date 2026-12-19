using System.Text.Json;
using NetGuardian.Core.Updates;
using Xunit;

namespace NetGuardian.Tests;

public sealed class UpdateSequenceStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("NetGuardian-sequence-").FullName;

    [Fact]
    public async Task 发行序列锁短暂被占用后读取会重试成功()
    {
        var state = new AcceptedRelease(1, new string('a', 64), new Version(2, 0, 1), new string('b', 64), 128,
            DateTimeOffset.UtcNow, UpdateRoute.PrimarySystem);
        await File.WriteAllTextAsync(Path.Combine(_root, "signed-release.json"), JsonSerializer.Serialize(state));
        var lockPath = Path.Combine(_root, "signed-release.lock");
        using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = new UpdateSequenceStore(() => _root);

        var read = Task.Run(store.Read);
        await Task.Delay(150);
        held.Dispose();

        var result = await read.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(state, result);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
