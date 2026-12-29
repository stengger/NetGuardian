using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using NetGuardian.App.Mcp;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class SpeedExposureTests
{
    [Fact]
    public async Task 实际采样按同一单调时钟标记探测和下一笔流量()
    {
        long ms = 15000;
        var trace = new SpeedTimeline();
        var at = DateTimeOffset.UtcNow;
        var samples = new List<TimedSample>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sampler = new PeerSampler(null, null)
        {
            SpeedTests = trace,
            Milliseconds = () => ms,
            Counter = () => new("test", ms, ms, null, ExitKind.Ethernet, null),
            Probe = (_, _) =>
            {
                if (ms == 16000)
                {
                    trace.Begin(1, ms + 100, at);
                    ms += 200;
                    trace.End(1, ms, at.AddMilliseconds(100));
                }
                return Task.FromResult((IPStatus.Success, 0));
            },
            Wait = (delay, _) => { ms += delay; return Task.CompletedTask; }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sampler.RunTimedAsync(sample =>
        {
            samples.Add(sample);
            if (samples.Count == 4) stop.Cancel();
            return Task.CompletedTask;
        }, stop.Token));
        Assert.Null(samples[0].SpeedTest);
        Assert.Equal(at, samples[1].SpeedTest!.StartUtc);
        Assert.Equal(at.AddMilliseconds(100), samples[2].SpeedTest!.EndUtc);
        Assert.Null(samples[3].SpeedTest);
    }

    [Fact]
    public void 测速样本可分页取证但不进入自然异常和自动片段()
    {
        var dir = Directory.CreateTempSubdirectory("ng-load-");
        try
        {
            var t = DateTimeOffset.UtcNow.AddSeconds(-10);
            var recorder = new Recorder();
            var trace = new SpeedExposure(t.AddSeconds(1), t.AddSeconds(2));
            var session = Guid.NewGuid();
            var journal = new DiagnosticJournal(dir.FullName);
            var p = TimedProbe.Unknown;
            var rows = Enumerable.Range(0, 3).Select(i => new JournalEntry(session, i + 1,
                new(new(t.AddSeconds(i), PublicA: i == 0 ? 10 : -1, PublicB: i == 0 ? 20 : -1)),
                null, p, p, p) { SpeedTest = i == 0 ? null : trace }).ToArray();
            foreach (var row in rows) recorder.Add(row.Frame, true, row.SpeedTest != null);
            Assert.Equal(0, recorder.Pending);
            var frames = recorder.Snapshot().Frames;
            Assert.Equal(3, frames.Length);
            var summary = PeerReport.Analyze(new("analyze_window", JsonSerializer.SerializeToElement(new { }), true),
                frames, recorder.SpeedSamples());
            var window = JsonSerializer.SerializeToElement(summary.Data).GetProperty("window");
            Assert.Equal(2, window.GetProperty("excludedSpeedSamples").GetInt32());
            Assert.Equal(1, window.GetProperty("local").GetProperty("samples").GetInt32());
            Assert.Equal(0, window.GetProperty("candidateCount").GetInt32());
            Assert.Equal(t.AddSeconds(2), window.GetProperty("endInclusive").GetDateTimeOffset());
            journal.AppendBatch(rows);
            var page = new JournalPages().Read(new("read_samples", JsonSerializer.SerializeToElement(new
            {
                id = session.ToString("N"), startSeconds = 0, seconds = 10
            }), true), journal, null, CancellationToken.None);
            var data = JsonSerializer.SerializeToElement(page.Data).GetProperty("samples");
            Assert.Equal(3, data.GetArrayLength());
            Assert.Equal(trace.StartUtc, data[1].GetProperty("speedTest").GetProperty("startUtc").GetDateTimeOffset());
            recorder.Add(new(new(t.AddSeconds(3), PublicA: -1, PublicB: -1)), true);
            Assert.Equal(1, recorder.Pending);
            recorder.Add(new(new(t.AddHours(1))));
            Assert.Empty(recorder.SpeedSamples());
        }
        finally { dir.Delete(true); }
    }
}
