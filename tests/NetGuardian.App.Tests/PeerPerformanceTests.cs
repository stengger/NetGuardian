using System.Diagnostics;
using System.IO;
using System.Text.Json;
using NetGuardian.App.Presentation;
using NetGuardian.App.Mcp;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class PeerPerformanceTests
{
    [Fact]
    public void 多个适配器取最忙引擎且不混合同号前缀或叠加重复项()
    {
        var values = ProcessGpu.Summarize(24,
        [
            ("pid_24_luid_0x00000000_0x00012345_phys_0_eng_2_engtype_VideoEncode", 30),
            ("pid_24_luid_0x00000000_0x00012345_phys_0_eng_2_engtype_VideoEncode#1", 30),
            ("pid_24_luid_0x00000000_0x00012346_phys_1_eng_2_engtype_VideoEncode", 42),
            ("pid_24_luid_0x00000000_0x00012346_phys_1_eng_4_engtype_3D", 92),
            ("pid_241_luid_0x00000000_0x00012346_phys_1_eng_4_engtype_VideoDecode", 99),
            ("pid_24_luid_0x00000000_0x00012346_phys_1_eng_4_engtype_VideoDecode", double.NaN)
        ]);
        Assert.Equal(42, values.Encode);
        Assert.Null(values.Decode);
        Assert.Equal(92, values.Peak);
        Assert.Null(ProcessGpu.Summarize(24, []).Peak);
    }

    [Fact]
    public async Task 慢速采集不重入且拒绝权限与过期均不沿用旧数值()
    {
        long now = 0;
        int reads = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var source = new PeerPerformanceSource(() => now, async token =>
        {
            if (Interlocked.Increment(ref reads) > 1) throw new UnauthorizedAccessException();
            ready.SetResult();
            await finish.Task.WaitAsync(token);
            return new(PerformanceState.Running, AppState.Responsive, 12, 2468, 43, 40, null, 0);
        }, stop.Token);
        await ready.Task.WaitAsync(stop.Token);
        Assert.Null(source.Latest());
        now = 1400;
        finish.SetResult();
        await Until(() => source.Latest()?.WorkingSetBytes == 2468, stop.Token);
        Assert.Equal(1400, source.Latest()!.AgeMs);
        now = 6100;
        Assert.Equal(PerformanceState.Stale, source.Latest()!.State);
        Assert.Null(source.Latest()!.Cpu);
        Assert.Equal(1, reads);
        await Until(() => source.Latest()?.State == PerformanceState.Denied, stop.Token);
        Assert.Null(source.Latest()!.WorkingSetBytes);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task 本进程实例与过期选择分开且不输出实例标识()
    {
        using var app = Process.GetCurrentProcess();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var key = new AppInstance(app.Id, app.StartTime.ToUniversalTime().Ticks);
        await using (var wrong = PeerPerformanceSource.ForProcess(key with { CreatedUtcTicks = key.CreatedUtcTicks - 1 }, stop.Token))
        {
            await Until(() => wrong.Latest() != null, stop.Token);
            Assert.Equal(PerformanceState.Exited, wrong.Latest()!.State);
        }
        await using var source = PeerPerformanceSource.ForProcess(key, stop.Token);
        await Until(() => source.Latest() != null, stop.Token);
        var item = source.Latest()!;
        Assert.True(item.WorkingSetBytes > 0);
        Assert.Null(item.Cpu);
        Assert.DoesNotContain("Pid", JsonSerializer.Serialize(item));
        Assert.DoesNotContain(app.ProcessName, JsonSerializer.Serialize(item));
        await Until(() => source.Latest()?.Cpu != null, stop.Token);
        Assert.InRange(source.Latest()!.Cpu!.Value, 0, 100);
    }

    [Fact]
    public async Task 性能采集阻塞时主循环继续发出各次探测并在退出时取消()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        int probes = 0;
        var sampler = new PeerSampler(null, null)
        {
            Counter = () => null,
            Probe = (_, _) => { probes++; return Task.FromResult((System.Net.NetworkInformation.IPStatus.Success, 5)); },
            PerformanceFactory = token => new(PeerSampler.TimestampMs, async cancellation =>
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, cancellation); }
                finally { released.TrySetResult(); }
                return AppPerformance.Missing(PerformanceState.Unknown);
            }, token)
        };
        int received = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sampler.RunTimedAsync(async sample =>
        {
            await started.Task.WaitAsync(stop.Token);
            Assert.Null(sample.Performance);
            if (++received == 3) stop.Cancel();
        }, stop.Token));
        Assert.Equal(3, received);
        Assert.Equal(6, probes);
        Assert.True(released.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task 慢速通道数值只存本机历史且拒绝非法状态()
    {
        var directory = Directory.CreateTempSubdirectory("ng-performance-");
        try
        {
            var journal = new DiagnosticJournal(directory.FullName);
            var writer = new JournalWriter(journal);
            var cpu = new AppPerformance(PerformanceState.Running, AppState.Responsive, 10.5, 1024000, 37, 30, null, 920) { Codec = 11 };
            var row = writer.Add(TimedSample.Untimed(new(DateTimeOffset.UtcNow)) with { Performance = cpu }, null);
            await writer.StopAsync();
            Assert.Equal(cpu, Assert.Single(journal.Snapshot().Rows).Performance);
            var call = new McpCall("read_samples", JsonSerializer.SerializeToElement(new
                { id = row.Session.ToString("N"), startSeconds = 0, seconds = 5 }), true);
            var result = new JournalPages().Read(call, journal, null, CancellationToken.None);
            var metrics = JsonSerializer.SerializeToElement(result.Data).GetProperty("samples")[0].GetProperty("selectedApp");
            Assert.Equal(920, metrics.GetProperty("ageMs").GetInt64());
            Assert.Equal(10.5, metrics.GetProperty("cpuPercentOfMachine").GetDouble());
            Assert.Equal(30, metrics.GetProperty("gpuEncodePercent").GetDouble());
            Assert.Equal(11, metrics.GetProperty("gpuCombinedVideoCodecPercent").GetDouble());
            Assert.Equal(JsonValueKind.Null, metrics.GetProperty("gpuDecodePercent").ValueKind);
            Assert.DoesNotContain("pid", metrics.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WorkingSetBytes", JsonSerializer.Serialize(row.Frame));
            Assert.Throws<InvalidDataException>(() => journal.AppendBatch([row with { Performance = cpu with { Cpu = 120 } }]));
            Assert.Throws<InvalidDataException>(() => journal.AppendBatch([row with { Performance = cpu with { AgeMs = 8000 } }]));
        }
        finally { directory.Delete(true); }
    }

    private static async Task Until(Func<bool> predicate, CancellationToken token)
    {
        while (!predicate()) await Task.Delay(10, token);
    }
}
