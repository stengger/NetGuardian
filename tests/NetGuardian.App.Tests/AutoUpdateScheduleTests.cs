using System.Net.Http;
using System.Text.Json;
using NetGuardian.App.Updates;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Updates;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class AutoUpdateScheduleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 检查或下载网络失败跨重启按五三十和一百二十分钟退避随后恢复六小时(bool downloading)
    {
        var run = new Scenario { Downloading = downloading };
        await run.Create().TryRunAsync();
        foreach (var minutes in new[] { 5, 30, 120, 360, 5 })
        {
            run.Settings = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(run.Settings))!;
            var next = run.Create();
            var before = run.Checks;
            run.Now = run.Now.AddMinutes(minutes).AddTicks(-1);
            await next.TryRunAsync();
            Assert.Equal(before, run.Checks);
            run.Now = run.Now.AddTicks(1);
            await next.TryRunAsync();
            Assert.Equal(before + 1, run.Checks);
        }
    }

    [Fact]
    public async Task 重试成功后不再提前检查()
    {
        var run = new Scenario();
        var coordinator = run.Create();
        await coordinator.TryRunAsync();
        run.Error = null;
        run.Now = run.Now.AddMinutes(5);
        await coordinator.TryRunAsync();
        Assert.Equal(2, run.Checks);
        run.Now = run.Now.AddHours(6).AddTicks(-1);
        await coordinator.TryRunAsync();
        Assert.Equal(2, run.Checks);
        run.Now = run.Now.AddTicks(1);
        await coordinator.TryRunAsync();
        Assert.Equal(3, run.Checks);
    }

    [Theory]
    [InlineData(UpdateError.VerificationFailed)]
    [InlineData(UpdateError.InvalidRelease)]
    [InlineData(UpdateError.Expired)]
    public async Task 签名和清单问题不触发短期重试(UpdateError error)
    {
        var run = new Scenario { Error = new UpdateException(error, "异常") };
        var coordinator = run.Create();
        await coordinator.TryRunAsync();
        run.Now = run.Now.AddMinutes(125);
        await coordinator.TryRunAsync();
        Assert.Equal(1, run.Checks);
    }

    [Fact]
    public async Task 检查超时重试而用户取消不重试()
    {
        var run = new Scenario { Error = new TaskCanceledException() };
        var coordinator = run.Create();
        await coordinator.TryRunAsync();
        run.Now = run.Now.AddMinutes(5);
        run.Cancelled = true;
        await coordinator.TryRunAsync();
        Assert.Equal(2, run.Checks);
        run.Now = run.Now.AddMinutes(120);
        await coordinator.TryRunAsync();
        Assert.Equal(2, run.Checks);
    }

    [Fact]
    public async Task 恢复仅在网络失败后提前补查一次且忽略抖动和并发()
    {
        var run = new Scenario { Error = new HttpRequestException() };
        var coordinator = run.Create();
        await coordinator.TryRunAsync();
        run.Now = run.Now.AddSeconds(59);
        await coordinator.TryRunAsync(networkRestored: true);
        Assert.Equal(1, run.Checks);
        run.Now = run.Now.AddSeconds(1);
        run.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = coordinator.TryRunAsync(networkRestored: true);
        Assert.Equal(2, run.Checks);
        run.Now = run.Now.AddHours(7);
        Assert.False(await coordinator.TryRunAsync(networkRestored: true));
        Assert.Equal(2, run.Checks);
        run.Pending.SetResult(UpdatePhase.Failed);
        await pending;
        run.Pending = null;
        run.Now = run.Now.AddMinutes(2);
        await run.Create().TryRunAsync(networkRestored: true);
        Assert.Equal(2, run.Checks);
    }

    [Fact]
    public async Task 开关关闭或会话占用不消耗重试退出后不写回迟到结果()
    {
        var run = new Scenario();
        var coordinator = run.Create();
        await coordinator.TryRunAsync();
        run.Now = run.Now.AddMinutes(5);
        run.Settings.AutoDownloadUpdates = false;
        await coordinator.TryRunAsync();
        run.Settings.AutoDownloadUpdates = true;
        run.Busy = true;
        await coordinator.TryRunAsync();
        Assert.Equal(1, run.Checks);
        run.Busy = false;
        run.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = coordinator.TryRunAsync();
        Assert.Equal(2, run.Checks);
        var saves = run.Saves;
        run.Active = false;
        run.Pending.SetResult(UpdatePhase.Failed);
        await pending;
        Assert.Equal(saves, run.Saves);
        Assert.Single(run.Errors);
    }

    [Fact]
    public void 线路日志只包含阶段线路与安全原因()
    {
        var status = new UpdateRouteStatus(UpdateRoute.MirrorDirect, UpdateStep.Manifest,
            [new(UpdateRoute.PrimarySystem, UpdateStep.Manifest, "HTTP 503"),
             new(UpdateRoute.MirrorSystem, UpdateStep.Download, "HTTP 502 https://user:secret@host/?key=secret")], null);
        var message = AutoUpdateCoordinator.DescribeFailure(new HttpRequestException("secret"), status);
        Assert.Contains("PrimarySystem", message);
        Assert.Contains("HTTP 503", message);
        Assert.Contains("MirrorSystem", message);
        Assert.Contains("Download", message);
        Assert.DoesNotContain("secret", message);
        Assert.DoesNotContain("host", message);
    }

    [Fact]
    public async Task 启动与常驻共用调度退出后停止()
    {
        using var stop = new CancellationTokenSource();
        var run = new Scenario { Error = null };
        var coordinator = run.Create();
        var waits = new List<TimeSpan>();
        await AutoUpdateSchedule.RunAsync(() => coordinator.TryRunAsync(), stop.Token, (delay, _) =>
        {
            waits.Add(delay);
            run.Now += delay;
            if (waits.Count == 362) stop.Cancel();
            return Task.CompletedTask;
        });
        Assert.Equal(TimeSpan.FromSeconds(5), waits[0]);
        Assert.Equal(TimeSpan.FromMinutes(1), waits[1]);
        Assert.Equal(2, run.Checks);
    }

    [Fact]
    public async Task 新配置已关闭时阻止检查或后续下载()
    {
        var settings = new AppSettings();
        var enabled = false;
        var checks = 0;
        var downloads = 0;
        var coordinator = new AutoUpdateCoordinator(settings, () => true, () => true, () => UpdatePhase.Available,
            () => false, (_, next) => next.Apply(settings), () =>
            {
                checks++;
                enabled = false;
                return Task.FromResult<UpdatePhase?>(UpdatePhase.Available);
            }, () => { downloads++; return Task.FromResult<UpdatePhase?>(UpdatePhase.Ready); },
            () => null, _ => { }, stillEnabled: () => enabled);
        await coordinator.TryRunAsync();
        Assert.Equal(0, checks);
        enabled = true;
        await coordinator.TryRunAsync();
        Assert.Equal(1, checks);
        Assert.Equal(0, downloads);
    }

    [Fact]
    public async Task 退避保存失败保留已成功保存的正常冷却()
    {
        var run = new Scenario { FailSave = 2 };
        var coordinator = run.Create();
        await coordinator.TryRunAsync();
        Assert.IsType<System.IO.IOException>(run.Errors.Last());
        run.Now = run.Now.AddMinutes(5);
        await coordinator.TryRunAsync();
        Assert.Equal(1, run.Checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 其他实例已占用冷却时只冲突一次且不覆盖退避(bool sameTime)
    {
        var directory = System.IO.Directory.CreateTempSubdirectory("NetGuardian-auto-schedule-");
        try
        {
            var store = new SettingsStore(System.IO.Path.Combine(directory.FullName, "settings.json"));
            store.Save(new AppSettings());
            var run = new Scenario { Settings = store.Load() };
            var other = new SettingsStore(store.Path);
            var occupied = new AutoUpdateSchedule(sameTime ? run.Now : run.Now.AddSeconds(-2), 1, true);
            Assert.True(other.TryUpdatePrimary(s => { occupied.Apply(s); return true; }, out _));

            var coordinator = new AutoUpdateCoordinator(run.Settings, () => true, () => true, () => UpdatePhase.Available,
                () => false, (previous, next) =>
                {
                    run.Saves++;
                    next.Commit(store, run.Settings.CreateSnapshot(), previous, saved => run.Settings.AcceptSavedSnapshot(saved));
                }, () => { run.Checks++; return Task.FromResult<UpdatePhase?>(UpdatePhase.NoUpdate); },
                () => throw new InvalidOperationException(), () => null, run.Errors.Add, run);
            await coordinator.TryRunAsync();
            run.Now = run.Now.AddMinutes(1);
            await coordinator.TryRunAsync();
            Assert.Equal(occupied, AutoUpdateSchedule.Read(run.Settings));
            Assert.Equal(occupied, AutoUpdateSchedule.Read(store.Load()));
            Assert.Equal(1, run.Saves);
            Assert.Equal(0, run.Checks);
            Assert.Single(run.Errors);
        }
        finally { directory.Delete(true); }
    }

    private sealed class Scenario : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 16, 1, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public AppSettings Settings = new();
        public int Checks;
        public bool Downloading;
        public bool Cancelled;
        public Exception? Error = new UpdateException(UpdateError.Network, "网络不可用");
        public readonly List<Exception> Errors = [];
        public bool Active = true;
        public bool Busy;
        public int Saves;
        public int FailSave;
        public TaskCompletionSource<UpdatePhase?>? Pending;
        public AutoUpdateCoordinator Create() => new(Settings, () => true, () => Active,
            () => UpdatePhase.Available, () => Busy, (_, next) =>
            {
                if (++Saves == FailSave) throw new System.IO.IOException();
                next.Apply(Settings);
            },
            () =>
            {
                Checks++;
                if (Pending is not null) return Pending.Task;
                return Task.FromResult<UpdatePhase?>(Cancelled ? null : Downloading ? UpdatePhase.Available :
                    Error is OperationCanceledException ? UpdatePhase.Cancelled :
                    Error is null ? UpdatePhase.NoUpdate : UpdatePhase.Failed);
            }, () => Task.FromResult<UpdatePhase?>(UpdatePhase.Failed), () => Error, Errors.Add, this);
    }
}
