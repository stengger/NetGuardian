using System.IO;
using System.Text.Json;
using NetGuardian.App.Mcp;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class ExperimentQueriesTests
{
    [Fact]
    public void 置顶仅延长匿名摘要并保持本机写操作不可通过查询执行()
    {
        var dir = Directory.CreateTempSubdirectory("ng-pinned-queries-");
        try
        {
            var journal = new DiagnosticJournal(Path.Combine(dir.FullName,"history"));
            var at = DateTimeOffset.UtcNow.AddDays(-8);
            var store = new ExperimentStore(Path.Combine(dir.FullName,"experiments"),()=>at.AddMinutes(5));
            var baseline = ExperimentSummary.From(ExperimentViewFixture.Rows(at),ExperimentLabels.Empty);
            store.Save(baseline);
            store.SetPinned(baseline.Id,true);
            var active = new ExperimentStore(Path.Combine(dir.FullName,"experiments"));
            McpReply Call(string name) => ExperimentQueries.Read(new(name,JsonSerializer.SerializeToElement(new {}),true),
                journal,active,CancellationToken.None);
            var item = JsonSerializer.SerializeToElement(Call("list_experiments").Data).GetProperty("items")[0];
            Assert.True(item.GetProperty("pinned").GetBoolean());
            Assert.True(item.GetProperty("ordinaryExpired").GetBoolean());
            Assert.False(item.GetProperty("detailsAvailable").GetBoolean());
            Assert.Equal("Expired",item.GetProperty("detailStatus").GetString());
            Assert.True(Call("pin_experiment").IsError);
            Assert.True(Call("delete_experiment").IsError);
            Assert.True(Assert.Single(active.Read()).Pinned);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void 满额实验列表按连接续读适配长请求且保留两个端的网络()
    {
        var dir = Directory.CreateTempSubdirectory("ng-exp-pages-");
        try
        {
            var journal = new DiagnosticJournal(Path.Combine(dir.FullName,"history"));
            var store = new ExperimentStore(Path.Combine(dir.FullName,"experiments"));
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            var row = new JournalEntry(Guid.NewGuid(),1,new(new(at)),null,TimedProbe.Unknown,TimedProbe.Unknown,TimedProbe.Unknown);
            var labels = new ExperimentLabels(Endpoint.Desktop,Endpoint.Laptop,ScreenCount.Single,1000,
                RemoteCategory.Wujie,LinkCategory.Cellular,Workload.GameAndVideo,Experience.Stutter)
                { Settings=new(144,ProxyCondition.Disabled,new(3840,2160),LinkCategory.Wireless,BackgroundLoad.Uploading) };
            for (var i=0; i<64; ++i) store.Save(ExperimentSummary.From([row],labels));
            var pages = new JournalPages();
            McpReply Read(int offset, JournalPages owner, CancellationToken token = default) =>
                ExperimentQueries.Read(new("list_experiments",JsonSerializer.SerializeToElement(new { offset }),true)
                    { Pages=owner },journal,store,token);
            var ids = new HashSet<string>();
            int offset=0;
            do
            {
                var reply = Read(offset,pages);
                Assert.False(reply.IsError);
                var result = JsonSerializer.SerializeToElement(reply.Data);
                var data = result.GetProperty("items");
                var first = data[0].GetProperty("trial");
                Assert.Equal("Cellular",first.GetProperty("controllerNetwork").GetString());
                Assert.Equal("Wireless",first.GetProperty("hostNetwork").GetString());
                Assert.Equal(144,first.GetProperty("targetFps").GetInt32());
                Assert.Equal(3840,first.GetProperty("targetWidth").GetInt32());
                foreach (var item in data.EnumerateArray()) Assert.True(ids.Add(item.GetProperty("id").GetString()!));
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc="2.0",id=new string('x',1022),
                    result=new { isError=false,content=new[] { new { type="text",text=JsonSerializer.Serialize(reply.Data) } } } });
                Assert.InRange(bytes.Length,1,48*1024);
                var next = result.GetProperty("nextOffset");
                offset = next.ValueKind == JsonValueKind.Null ? 0 : next.GetInt32();
                if (offset > 0) Assert.True(Read(offset,new()).IsError);
            } while (offset>0);
            Assert.Equal(64,ids.Count);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Assert.Throws<OperationCanceledException>(() => Read(0,pages,cancel.Token));
            var pending = JsonSerializer.SerializeToElement(Read(0,pages).Data).GetProperty("nextOffset");
            Assert.Equal(JsonValueKind.Number,pending.ValueKind);
            if (pending.ValueKind == JsonValueKind.Number)
            {
                store.Save(ExperimentSummary.From([row],labels));
                Assert.True(Read(pending.GetInt32(),pages).IsError);
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void 只读查询显示基准是否仍有明细且不能保存或猜测标识()
    {
        var dir = Directory.CreateTempSubdirectory("ng-exp-query-");
        try
        {
            var id = Guid.NewGuid();
            var journal = new DiagnosticJournal(Path.Combine(dir.FullName, "history"));
            var store = new ExperimentStore(Path.Combine(dir.FullName, "baselines"));
            var now = DateTimeOffset.UtcNow.AddSeconds(-90);
            JournalEntry[] rows = Enumerable.Range(0, 20).Select(i => new JournalEntry(id, i+1,
                new(new(now.AddSeconds(i))), null, TimedProbe.Unknown, TimedProbe.Unknown, TimedProbe.Unknown)).ToArray();
            journal.AppendBatch(rows);
            var a = ExperimentSummary.From(rows[..10], ExperimentLabels.Empty);
            var b = ExperimentSummary.From(rows[10..], ExperimentLabels.Empty with { Controller = Endpoint.PhoneB });
            store.Save(a);
            store.Save(b);
            string first = a.Id.ToString("N"), second = b.Id.ToString("N");
            McpReply Call(string name, object args) => ExperimentQueries.Read(new(name, JsonSerializer.SerializeToElement(args), true),
                journal, store, CancellationToken.None);
            var data = JsonSerializer.SerializeToElement(Call("list_experiments", new { }).Data);
            var saved = data.GetProperty("items");
            Assert.Equal(2, saved.GetArrayLength());
            Assert.True(saved[0].GetProperty("detailsAvailable").GetBoolean());
            Assert.DoesNotContain(dir.FullName, saved.ToString());
            var reply = Call("compare_experiments", new { first, second });
            Assert.False(reply.IsError);
            Assert.Contains("Controller", JsonSerializer.Serialize(reply.Data));
            Assert.True(Call("compare_experiments", new { first, second = first }).IsError);
            Assert.True(Call("compare_experiments", new { first, second = Guid.NewGuid().ToString("N") }).IsError);
            Assert.True(Call("save_experiment", new { }).IsError);
            Assert.Equal(2, store.Read().Length);
            var history = Call("analyze_history", new { id = id.ToString("N"), startSeconds = 0, seconds = 20 });
            Assert.False(history.IsError);
            Assert.Contains("Unmatched", JsonSerializer.Serialize(history.Data));
            var result = JsonSerializer.SerializeToElement(history.Data);
            Assert.Equal(20,result.GetProperty("uplink").GetProperty("NoRegularWindow").GetInt32());
            Assert.Equal(4,result.GetProperty("uplink").GetProperty("Regular").GetArrayLength());
            Assert.Equal(JsonValueKind.Null,result.GetProperty("uplink").GetProperty("PublicA").GetProperty("P95Ms").ValueKind);
            var line = DiagnosticTimeline.Build(rows, 50, [], []);
            string report = PeerInsights.Report(line, false);
            Assert.Contains("无法配准", report);
            Assert.Contains("反例", report);
            Assert.Contains("未采集", report);
            Assert.Contains("下一次", report);
            Assert.DoesNotContain("0.0 Mbps", report);
            Assert.DoesNotContain(id.ToString(), report);
            Assert.Contains("Counterexample", PeerInsights.Report(line, true));
        }
        finally { dir.Delete(true); }
    }
}
