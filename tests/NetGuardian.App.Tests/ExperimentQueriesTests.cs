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
