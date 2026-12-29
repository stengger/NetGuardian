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
    public void 八条完整手记与最长请求编号仍在响应上限内且缺测不能写成零()
    {
        var dir=Directory.CreateTempSubdirectory("ng-manual-maximum-");
        try
        {
            var store=new ExperimentStore(Path.Combine(dir.FullName,"baselines"));
            var journal=new DiagnosticJournal(Path.Combine(dir.FullName,"history"));
            ExperimentSummary Sample(int minutes, int rate, Experience feeling)
            {
                var rows=ExperimentViewFixture.Rows(DateTimeOffset.UtcNow.AddMinutes(-minutes),60)
                    .Select(r => r with { PublicA=TimedProbe.Unknown,PublicB=TimedProbe.Unknown }).ToArray();
                var line=PeerInsights.Timeline(rows,60,[],[],null);
                var raw=line.Summary;
                var marks=Enumerable.Range(0,8).Select(i => new StreamMark(57000+i,null,StreamSide.Controller,
                    StreamSymptom.Skipping,StreamMode.Direct,StreamSource.Manual,
                    new(999999.999,9999.999,99.999,3599999.999),new(16384,16384))
                    { Uplink=StreamUplink.At(raw,rows,57000+i) }).ToArray();
                var labels = new ExperimentLabels(Endpoint.Laptop,Endpoint.Desktop,ScreenCount.Dual,rate,
                    RemoteCategory.Wujie,LinkCategory.Wireless,Workload.GameAndVideo,feeling)
                {
                    Settings=new(1000,ProxyCondition.Enabled,new(16384,16384),LinkCategory.Wireless,BackgroundLoad.Quiet)
                };
                var value = raw with { Labels=labels,
                    Stream=new(raw.Session,raw.First,raw.Last,[.. marks],StreamSignals.From(line,rows)) };
                store.Save(value);
                return value;
            }
            var a=Sample(10,999,Experience.Stutter);
            var b=Sample(5,1000,Experience.Mixed);
            var args=new { first=a.Id.ToString("N"),second=b.Id.ToString("N") };
            var reply=ExperimentQueries.Read(new("compare_experiments",JsonSerializer.SerializeToElement(args),true),
                journal,store,default);
            Assert.False(reply.IsError);
            var data=JsonSerializer.SerializeToElement(reply.Data);
            var report=data.GetProperty("report").GetString()!;
            Assert.Contains("无有效探测",report);
            Assert.DoesNotContain("0/0",report);
            Assert.DoesNotContain(a.Session.ToString(),report);
            Assert.Contains("此前完整窗口最高档 ≥75 Mbps",report);
            var stream=data.GetProperty("second").GetProperty("labels").GetProperty("stream");
            var last=stream.GetProperty("observations")[7];
            Assert.Equal("<15",last.GetProperty("localUpload").GetProperty("windowBandMbps").GetString());
            Assert.Equal("≥75",last.GetProperty("localUpload").GetProperty("earlierPeakBandMbps").GetString());
            var wire=JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc="2.0", id=new string('q',1022),
                result=new { isError=false,content=new[]{new { type="text",text=JsonSerializer.Serialize(reply.Data) }} } });
            Assert.InRange(wire.Length+1,1,48*1024);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void 手动串流多项观察分页保留零值区间与来源且不泄露本机标识()
    {
        var dir = Directory.CreateTempSubdirectory("ng-manual-mcp-");
        try
        {
            var journal = new DiagnosticJournal(Path.Combine(dir.FullName,"journal"));
            var store = new ExperimentStore(Path.Combine(dir.FullName,"experiments"));
            var start = DateTimeOffset.UtcNow.AddMinutes(-14);
            var summary = new List<ExperimentSummary>();
            for (int n=0; n<16; n++)
            {
                var rows = ExperimentViewFixture.Rows(start.AddSeconds(n*40));
                var line = PeerInsights.Timeline(rows,60,[],[],null);
                var log = new StreamLog(line.Summary.Session,line.Summary.First,line.Summary.Last,
                    [.. Enumerable.Range(0,StreamLog.Limit).Select(i => new StreamMark(i==0 ? 10000 : 11000+i,
                        i==0 ? null : 21000+i,StreamSide.Controller,i==0 ? StreamSymptom.Blurry : StreamSymptom.Smooth,
                        StreamMode.Relay,StreamSource.Manual,i==0 ? new(22.8,21,43.4,null) : new(28.1,48,0,11),
                        new(1920,1080)))],StreamSignals.From(line,rows));
                var item = line.Summary with { Stream=log,Labels=ExperimentLabels.Empty with { BitrateMbps=30 } };
                store.Save(item);
                summary.Add(item);
            }
            var owner = new JournalPages();
            McpReply Call(string name,object args) => ExperimentQueries.Read(
                new(name,JsonSerializer.SerializeToElement(args),true) { Pages=owner },journal,store,default);
            JsonElement Read(McpReply reply)
            {
                Assert.False(reply.IsError);
                var plain = JsonSerializer.Serialize(reply.Data);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc="2.0",id=new string('x',1022),
                    result=new { isError=false,content=new[] { new { type="text",text=plain } } } });
                Assert.InRange(bytes.Length+1,1,48*1024);
                Assert.DoesNotContain(dir.FullName,plain);
                foreach (var item in summary)
                {
                    Assert.DoesNotContain(item.Session.ToString("N"),plain);
                    Assert.DoesNotContain(item.Session.ToString("D"),plain);
                }
                return JsonSerializer.SerializeToElement(reply.Data);
            }
            int offset=0,pages=0;
            var ids = new HashSet<string>();
            do
            {
                var page = Read(Call("list_experiments",new { offset }));
                foreach (var row in page.GetProperty("items").EnumerateArray())
                {
                    Assert.True(ids.Add(row.GetProperty("id").GetString()!));
                    Assert.Equal(30,row.GetProperty("bitrateMbps").GetInt32());
                    var marks = row.GetProperty("stream").GetProperty("observations");
                    Assert.Equal(8,marks.GetArrayLength());
                    Assert.Equal("Manual",marks[0].GetProperty("source").GetString());
                    Assert.Equal("Blurry",marks[0].GetProperty("symptom").GetString());
                    Assert.Equal("point",marks[0].GetProperty("precision").GetString());
                    Assert.Equal(22.8,marks[0].GetProperty("actualMbps").GetDouble());
                    Assert.Equal(21,marks[0].GetProperty("actualFps").GetInt32());
                    Assert.Equal(43.4,marks[0].GetProperty("lossPercent").GetDouble());
                    Assert.Equal(JsonValueKind.Null,marks[0].GetProperty("frameMs").ValueKind);
                    Assert.Equal(0,marks[1].GetProperty("lossPercent").GetDouble());
                    Assert.Equal("range",marks[1].GetProperty("precision").GetString());
                    Assert.Equal(21001,marks[1].GetProperty("endExclusiveMs").GetInt32());
                }
                pages++;
                var cursor = page.GetProperty("nextOffset");
                offset = cursor.ValueKind==JsonValueKind.Null ? 0 : cursor.GetInt32();
            } while(offset>0);
            Assert.True(pages>1);
            Assert.Equal(16,ids.Count);
            var args = new { first=summary[0].Id.ToString("N"), second=summary[1].Id.ToString("N") };
            var report = Read(Call("compare_experiments",args)).GetProperty("report").GetString();
            Assert.Equal(PeerInsights.Comparison(summary[0],summary[1],store.Read(),false),report);
            Assert.Contains("手动串流观察",report);
            Assert.Contains("网卡峰值窗在前",report);
            Assert.Contains("仅时段",report);
            Assert.Contains("loss 0%",report);
            Assert.Contains("进程发送峰值 —",report);
            Assert.True(Call("save_stream_mark",args).IsError);
            var firstPage = Read(Call("list_experiments",new { offset=0 }));
            var nextOffset = firstPage.GetProperty("nextOffset").GetInt32();
            store.SetPinned(summary[^1].Id,true);
            Assert.True(Call("list_experiments",new { offset=nextOffset }).IsError);
        }
        finally { dir.Delete(true); }
    }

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
