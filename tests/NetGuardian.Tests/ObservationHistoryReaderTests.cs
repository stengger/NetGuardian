using System.Text.Json;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class ObservationHistoryReaderTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("ng-observation-").FullName;
    private static readonly DateTimeOffset At = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
    private static string Line(string id, int second) => JsonSerializer.Serialize(new JournalRecord
    {
        Timestamp = At.AddSeconds(second), Type = "observation", Schema = 2,
        Observation = new(id, "session", At.AddSeconds(second), ObservationState.Healthy, 180)
    });

    [Fact]
    public void 增量读取完整行并去重且支持截断重写和删除()
    {
        var first = Directory.CreateDirectory(Path.Combine(directory, "one")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(directory, "two")).FullName;
        var path = Path.Combine(first, "events-202611.jsonl");
        File.WriteAllText(path, Line("one", 0) + "\n" + Line("two", 30));
        var reader = new ObservationHistoryReader([first, second]);
        var initial = reader.Read();
        Assert.Single(initial);
        Assert.Same(initial, reader.Read());
        File.AppendAllText(path, "\n");
        Assert.Equal(2, reader.Read().Count);
        var copy = Path.Combine(second, Path.GetFileName(path));
        File.Copy(path, copy);
        Assert.Equal(2, reader.Read().Count);
        File.WriteAllText(path, Line("new", 60) + "\n");
        Assert.Equal(3, reader.Read().Count);
        File.Delete(copy);
        Assert.Equal("new", Assert.Single(reader.Read()).Id);
        Directory.Delete(first, true);
        Assert.Empty(reader.Read());
    }

    [Fact]
    public void 坏记录不阻止有效记录且等长改写刷新缓存()
    {
        var path = Path.Combine(directory, "events-202611.jsonl");
        File.WriteAllText(path, "{bad}\n" + Line("one", 0) + "\n");
        var reader = new ObservationHistoryReader([directory]);
        Assert.Equal("one", Assert.Single(reader.Read()).Id);
        Assert.NotEmpty(reader.Errors);
        File.WriteAllText(path, "{bad}\n" + Line("two", 0) + "\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(1));
        Assert.Equal("two", Assert.Single(reader.Read()).Id);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(300)]
    [InlineData(3600)]
    public async Task 实际探测每次记录健康点且重启监控更换会话(int interval)
    {
        var clock = new Clock();
        var policy = new MonitorPolicy { CheckIntervalSeconds = interval, EnableAutoSwitch = false, EnableCurrentWifiReconnect = false };
        using var engine = new MonitoringEngine(new FakeWifiClient { CurrentSsid = "测试" }, new Tester(), new FakeCommandRunner(), () => policy, () => [], clock);
        new EventJournal(directory, clock).ObserveIncidents(engine, "测试");
        engine.Start();
        await engine.CheckNowAsync();
        clock.Advance(30);
        await engine.CheckNowAsync();
        var reader = new ObservationHistoryReader([directory]);
        var healthy = reader.Read().Where(o => o.State == ObservationState.Healthy).ToArray();
        Assert.Equal(2, healthy.Length);
        Assert.All(healthy, o => Assert.Equal(interval + 122, o.MaxSilenceSeconds));
        engine.Stop();
        engine.Start();
        clock.Advance(30);
        await engine.CheckNowAsync();
        engine.Stop();
        var all = reader.Read();
        Assert.Equal(2, all.Select(o => o.Session).Distinct().Count());
        Assert.Equal(4, all.Count(o => o.State == ObservationState.Boundary));
    }

    [Theory]
    [InlineData(NetworkState.Healthy, false, ObservationState.Unknown)]
    [InlineData(NetworkState.InternetIssue, false, ObservationState.Offline)]
    [InlineData(NetworkState.Failed, false, ObservationState.Unknown)]
    public async Task 观测区分明确断网与证据不足(NetworkState state, bool https, ObservationState expected)
    {
        var clock = new Clock();
        var policy = new MonitorPolicy { CheckIntervalSeconds = 60, EnableAutoSwitch = false, EnableCurrentWifiReconnect = false };
        using var engine = new MonitoringEngine(new FakeWifiClient { CurrentSsid = "测试" }, new Tester(state, https), new FakeCommandRunner(), () => policy, () => [], clock);
        new EventJournal(directory, clock).ObserveIncidents(engine, "测试");
        engine.Start();
        await engine.CheckNowAsync();
        var point = Assert.Single(new ObservationHistoryReader([directory]).Read(), o => o.State != ObservationState.Boundary);
        Assert.Equal(expected, point.State);
        Assert.Equal(132, point.MaxSilenceSeconds);
    }

    [Fact]
    public void 大日志重复刷新保留缓存且冲突标识保留未知断点()
    {
        var path = Path.Combine(directory, "events-202611.jsonl");
        File.WriteAllLines(path, Enumerable.Range(0, 10000).Select(i => Line(i.ToString(), i)));
        var reader = new ObservationHistoryReader([directory]);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var initial = reader.Read();
        var firstMs = watch.ElapsedMilliseconds;
        Assert.Equal(10000, initial.Count);
        watch.Restart();
        for (var i = 0; i < 20; i++) Assert.Same(initial, reader.Read());
        Console.WriteLine($"观测读取：10000点首次{firstMs}毫秒，20次无增量刷新{watch.ElapsedMilliseconds}毫秒。");
        File.AppendAllText(path, Line("0", 0).Replace("Healthy", "Offline") + "\n");
        Assert.Equal(ObservationState.Unknown, Assert.Single(reader.Read(), o => o.Id == "0").State);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = At;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }
    private sealed class Tester(NetworkState state = NetworkState.Healthy, bool https = true) : IConnectivityTester
    {
        public Task<ConnectivityReport> RunFullCheckAsync(MonitorPolicy policy, string? currentSsid, WifiAdapterDiagnostics? wifiDiagnostics = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConnectivityReport { State = state, CurrentSsid = currentSsid, Probes = https ? [new("HTTPS one", true)] : [] });
    }
    public void Dispose() => Directory.Delete(directory, true);
}
