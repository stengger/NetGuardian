using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class PinnedExperimentTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ng-pinned-");
    private DateTimeOffset _now = new(2026,12,30,19,0,0,TimeSpan.Zero);
    private ExperimentStore Open() => new(_dir.FullName, () => _now);
    private ExperimentSummary Item()
    {
        var sample = ExperimentComparisonTests.Create(ExperimentLabels.Empty);
        return sample with { First=_now.AddSeconds(-4),Last=_now };
    }

    [Fact]
    public void 第七天跨月置顶保留摘要但不延长明细和取消后清除()
    {
        var store = Open();
        var normal = Item();
        var baseline = Item();
        store.Save(normal);
        store.Save(baseline);
        store.SetPinned(baseline.Id,true);
        _now = _now.AddDays(7).AddTicks(-1);
        Assert.Equal(2,Open().Read().Length);
        _now = _now.AddTicks(1);
        var pinned = Assert.Single(Open().Read());
        Assert.True(pinned.Pinned);
        Assert.Equal(baseline.Id,pinned.Id);
        Assert.Equal(_now,pinned.Expires);
        Assert.False(pinned.DetailsAvailable([],_now));
        _now = _now.AddDays(1);
        Assert.Single(store.Read());
        store.SetPinned(pinned.Id,false);
        Assert.Empty(Open().Read());
    }

    [Fact]
    public void 回拨隐藏未来记录不允许借写入挤掉基准()
    {
        var store = Open();
        var item = Item();
        store.Save(item);
        store.SetPinned(item.Id,true);
        _now = _now.AddSeconds(-1);
        Assert.Empty(Open().Read());
        Assert.Throws<InvalidDataException>(() => store.Save(Item()));
        _now = _now.AddSeconds(1);
        Assert.True(Assert.Single(Open().Read()).Pinned);
    }

    [Fact]
    public void 八份置顶计入六十四条且新写入不挤掉基准()
    {
        var store = Open();
        var items = Enumerable.Range(0,65).Select(_ => Item()).ToArray();
        foreach (var row in items[..9]) store.Save(row);
        foreach (var row in items[..8]) store.SetPinned(row.Id,true);
        Assert.Throws<InvalidDataException>(() => store.SetPinned(items[8].Id,true));
        Assert.Throws<InvalidDataException>(() => store.Save(Item() with { Pinned=true }));
        foreach (var row in items[9..]) store.Save(row);
        var result = Open().Read();
        Assert.Equal(64,result.Length);
        Assert.Equal(8,result.Count(r => r.Pinned));
        Assert.All(items[..8],old => Assert.Contains(result,r => r.Id==old.Id && r.Pinned));
        Assert.DoesNotContain(result,r => r.Id==items[8].Id);
        Assert.Equal(items[^1],result[8]);
        store.SetPinned(items[0].Id,false);
        Assert.False(store.Read().Single(r => r.Id==items[0].Id).Pinned);
        store.Delete(items[1].Id);
        Assert.DoesNotContain(store.Read(),r => r.Id==items[1].Id);
        Assert.Throws<InvalidDataException>(() => store.Delete(items[1].Id));
        Assert.Single(_dir.GetFiles());
    }

    [Fact]
    public void 取消跨越到期边界时须再次确认()
    {
        var store = Open();
        var entry = Item();
        store.Save(entry);
        store.SetPinned(entry.Id,true);
        _now = _now.AddDays(7);
        Assert.Throws<InvalidDataException>(() => store.SetPinned(entry.Id,false,false));
        Assert.True(Assert.Single(store.Read()).Pinned);
        store.SetPinned(entry.Id,false,true);
        Assert.Empty(store.Read());
    }

    [Fact]
    public void 严格读旧版且升级中断和回读不一致均原样恢复()
    {
        var file = Path.Combine(_dir.FullName,"experiments-v1.json");
        var row = Item();
        var legacy = JsonSerializer.SerializeToNode(row,new JsonSerializerOptions { IgnoreReadOnlyProperties=true })!;
        legacy.AsObject().Remove("Pinned");
        var json = JsonSerializer.Serialize(new { Schema=1,Rows=new[] { legacy } });
        Assert.Contains("\"Schema\":1",json);
        Assert.DoesNotContain("\"Pinned\"",json);
        File.WriteAllText(file,json);
        var original = File.ReadAllBytes(file);
        Assert.Equal(row,Assert.Single(Open().Read()));
        var broken = new ExperimentStore(_dir.FullName,() => _now)
        {
            BeforeReplace = () =>
            {
                Assert.Equal(original,File.ReadAllBytes(Assert.Single(_dir.GetFiles("*.rollback")).FullName));
                throw new IOException();
            }
        };
        Assert.Throws<IOException>(() => broken.SetPinned(row.Id,true));
        Assert.Equal(original,File.ReadAllBytes(file));
        Assert.Single(_dir.GetFiles());
        var failVerification = new ExperimentStore(_dir.FullName,() => _now)
        {
            BeforeVerify = () => File.WriteAllText(file,"{}")
        };
        Assert.Throws<IOException>(() => failVerification.SetPinned(row.Id,true));
        Assert.Equal(original,File.ReadAllBytes(file));
        Assert.Single(_dir.GetFiles());
        Open().SetPinned(row.Id,true);
        Assert.True(Assert.Single(Open().Read()).Pinned);
        var updated = File.ReadAllText(file);
        Assert.Contains("\"Schema\":2",updated);
        File.WriteAllText(file,updated.Replace("\"Schema\":2","\"Schema\":1"));
        Assert.Throws<InvalidDataException>(() => Open().Read());
        File.WriteAllText(file,updated.Replace("\"Schema\":2","\"Schema\":2,\"Schema\":2"));
        Assert.Throws<InvalidDataException>(() => Open().Read());
    }

    [Fact]
    public void 超限和写入冲突不得损坏或替换已有文件()
    {
        var file = Path.Combine(_dir.FullName,"experiments-v1.json");
        var store = Open();
        var first = Item();
        store.Save(first);
        var original = File.ReadAllBytes(file);
        Assert.Throws<InvalidDataException>(() => store.Save(first with { Gaps=1 }));
        using (File.Create(file+".lock"))
            Assert.Throws<IOException>(() => store.SetPinned(first.Id,true));
        File.Delete(file+".lock");
        Assert.Equal(original,File.ReadAllBytes(file));
        var huge = new byte[256*1024+1];
        File.WriteAllBytes(file,huge);
        Assert.Throws<InvalidDataException>(() => store.Read());
        Assert.Throws<InvalidDataException>(() => store.Save(Item()));
        Assert.Equal(huge,File.ReadAllBytes(file));
        Assert.Single(_dir.GetFiles());
    }

    [Fact]
    public async Task 不同实例同时保存删除与置顶保留各自结果()
    {
        var a = Item();
        var b = Item();
        var c = Item();
        Open().Save(a);
        Open().Save(b);
        await Task.WhenAll(Task.Run(() => Open().Save(c)),Task.Run(() => Open().Delete(b.Id)),
            Task.Run(() => Open().SetPinned(a.Id,true)));
        var result = Open().Read();
        Assert.Equal(2,result.Length);
        Assert.Equal(a with { Pinned=true },result[0]);
        Assert.Equal(c,result[1]);
        Assert.Single(_dir.GetFiles());
    }

    [Theory]
    [InlineData(1, "analysis")]
    [InlineData(1, "labels")]
    [InlineData(1, "summary")]
    [InlineData(2, "pinned")]
    [InlineData(2, "derived")]
    [InlineData(2, "overflow")]
    [InlineData(2, "timing")]
    [InlineData(2, "reply")]
    public void 缺失或不一致的摘要不得补默认值重写(int schema,string change)
    {
        var item = Item();
        var store = Open();
        store.Save(item);
        var file = Assert.Single(_dir.GetFiles()).FullName;
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(file))!;
        root["Schema"] = schema;
        var row = root["Rows"]![0]!.AsObject();
        if (schema == 1 || change == "pinned") Assert.True(row.Remove("Pinned"));
        if (change == "analysis") Assert.True(row["Analysis"]!.AsObject().Remove("CalibratedSamples"));
        if (change == "labels") Assert.True(row["Labels"]!.AsObject().Remove("Network"));
        if (change == "summary") Assert.True(row.Remove("MeanCpu"));
        if (change == "derived") row["Expires"] = item.Expires.AddYears(2);
        if (change == "timing") row["Analysis"]!["CalibratedSamples"] = item.Count+1;
        if (change == "reply") row["ProbeP95Ms"] = -1;
        if (change == "overflow")
        {
            row["Analysis"]!["HighWithIssue"] = int.MaxValue;
            row["Analysis"]!["HighWithReplies"] = int.MaxValue;
            row["Analysis"]!["OtherWithIssue"] = item.Count+2-item.Analysis.Unmatched;
        }
        File.WriteAllText(file,root.ToJsonString());
        var bytes = File.ReadAllBytes(file);
        Assert.Throws<InvalidDataException>(() => store.Read());
        Assert.Throws<InvalidDataException>(() => store.Save(Item()));
        Assert.Equal(bytes,File.ReadAllBytes(file));
    }

    public void Dispose() => _dir.Delete(true);
}
