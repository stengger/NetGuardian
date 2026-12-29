using System.IO;
using System.Text.Json;
using NetGuardian.App.Mcp;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class TrafficQueriesTests
{
    [Fact]
    public void 进程满页与网卡峰值窗口不泄漏身份且嵌套响应预留长请求编号()
    {
        var dir = Directory.CreateTempSubdirectory("ng-anonymous-");
        try
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()-120);
            var session = Guid.NewGuid();
            var journal = new DiagnosticJournal(Path.Combine(dir.FullName,"history"));
            var details = new TrafficJournal(Path.Combine(dir.FullName,"traffic"));
            var history = new TrafficMinuteStore(Path.Combine(dir.FullName,"minute"));
            var capture = Guid.NewGuid();
            var p = TimedProbe.Unknown;
            journal.AppendBatch([new(session,1,new(new(at,ExitKind.Ethernet,1)),null,p,p,p,0,at),
                new(session,2,new(new(at.AddSeconds(1.2),ExitKind.Ethernet,1,Up:15_000_000,Down:10)),
                    new(200,1200),p,p,p,1200,at)]);
            var paths = new TrafficPath[] { new(TrafficScope.Loopback,Proxy:true),new(TrafficScope.SameHost),
                new(TrafficScope.OnLink,TrafficInterface.Physical),new(TrafficScope.OffLink,TrafficInterface.Other),
                new(TrafficScope.Unknown,TrafficInterface.VirtualOrTunnel), default };
            var parts = Enumerable.Range(1,40).SelectMany(i => paths.Select(path =>
                new TrafficPart(path,new(i,0,1_000_000_000+i,1_000_000_000-i,path.Proxy?0:300,path.Proxy?0:400)))).ToArray();
            var apps = parts.GroupBy(t => t.Bytes.App).Select(g =>
                TrafficScopeRules.Sum(g.Key,g.Select(t => t.Bytes))).ToArray();
            foreach (var batch in Enumerable.Range(0,60).Chunk(5))
                details.Append(session,batch.Select(i =>
                    new AppTrafficSecond(capture,at.AddSeconds(i),TrafficQuality.Measured,apps) { Parts=parts }).ToArray());
            var args = new { id=session.ToString("N"), seconds=60 };
            McpReply Read(object query,CancellationToken token=default) => TrafficQueries.Read(
                new("rank_traffic",JsonSerializer.SerializeToElement(query),true),journal,details,history,token);
            var reply = Read(args);
            Assert.False(reply.IsError);
            var data = JsonSerializer.SerializeToElement(reply.Data);
            Assert.True(data.GetProperty("truncated").GetBoolean());
            Assert.Equal(60,data.GetProperty("secondsMeasured").GetArrayLength());
            Assert.InRange(data.GetProperty("upload").GetArrayLength(),1,20);
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc="2.0",id=new string('A',1020),
                result=new { isError=false,content=new[] { new { type="text",text=data.GetRawText() } } } }).Length < 48*1024);
            var peak = JsonSerializer.SerializeToElement(Read(new { args.id,args.seconds,atUploadPeak=true }).Data);
            Assert.Contains("代理转发",peak.GetProperty("limits").GetString());
            Assert.Contains("重复计数",peak.GetProperty("limits").GetString());
            Assert.Equal(1,peak.GetProperty("coveredSeconds").GetInt32());
            Assert.Equal(at,peak.GetProperty("startUtc").GetDateTimeOffset());
            Assert.Equal(120,peak.GetProperty("peak").GetProperty("Mbps").GetDouble());
            Assert.DoesNotContain(dir.FullName,peak.GetRawText());
            Assert.True(Read(new { seconds=60,atUploadPeak=true }).IsError);
            Assert.Throws<OperationCanceledException>(() => Read(args,new(true)));
        }
        finally { dir.Delete(true); }
    }
}
