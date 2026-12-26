using System.IO;
using NetGuardian.App.Updates;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Updates;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class AutoUpdateCoordinatorTests
{
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task 不满足开关安装目录或应用生命周期条件时跳过(bool enabled, bool installed, bool active)
    {
        using var run = new UpdateRun { Installed = installed, Active = active };
        run.Settings.AutoDownloadUpdates = enabled;
        Assert.False(await run.Coordinator.TryRunAsync());
        Assert.Equal(0, run.Checks);
        Assert.Null(run.Settings.LastAutoUpdateCheckUtc);
    }

    [Fact]
    public async Task 六小时冷却期间不重复检查且到期后可再次检查()
    {
        using var run = new UpdateRun { Available = false };
        await run.Coordinator.TryRunAsync();
        Assert.Equal(run.Clock.Now, run.SavedCheckTime);
        run.Clock.Now = run.Clock.Now.AddHours(6).AddTicks(-1);
        await run.Coordinator.TryRunAsync();
        Assert.Equal(1, run.Checks);
        run.Clock.Now = run.Clock.Now.AddTicks(1);
        await run.Coordinator.TryRunAsync();
        Assert.Equal(2, run.Checks);
        Assert.Equal(run.Clock.Now, run.SavedCheckTime);
    }

    [Fact]
    public async Task 检查发现新版后下载并停留在就绪阶段()
    {
        using var run = new UpdateRun();
        Assert.True(await run.Coordinator.TryRunAsync());
        Assert.Equal(1, run.Downloads);
        Assert.Equal(UpdatePhase.Ready, run.Session.Phase);
        Assert.NotNull(run.Session.Downloaded);
    }

    [Fact]
    public async Task 已经就绪时以及检查发现缓存时均不重复下载()
    {
        using var run = new UpdateRun { Cached = true };
        Assert.False(await run.Coordinator.TryRunAsync());
        Assert.Equal(UpdatePhase.Ready, run.Session.Phase);
        run.Clock.Now = run.Clock.Now.AddHours(6);
        Assert.False(await run.Coordinator.TryRunAsync());
        Assert.Equal(1, run.Checks);
        Assert.Equal(0, run.Downloads);
    }

    [Theory]
    [InlineData((int)UpdatePhase.Checking)]
    [InlineData((int)UpdatePhase.Downloading)]
    [InlineData((int)UpdatePhase.Installing)]
    [InlineData((int)UpdatePhase.WaitingForExit)]
    public async Task 更新会话被占用时不抢占(int phase)
    {
        using var run = new UpdateRun { PhaseOverride = (UpdatePhase)phase };
        Assert.False(await run.Coordinator.TryRunAsync());
        Assert.Equal(0, run.Checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 检查失败或下载失败时保存状态并记录错误(bool duringDownload)
    {
        using var run = new UpdateRun { Failure = new IOException("测试网络失败"), FailDownload = duringDownload };
        Assert.False(await run.Coordinator.TryRunAsync());
        Assert.Equal(UpdatePhase.Failed, run.Session.Phase);
        Assert.Same(run.Failure, Assert.Single(run.Errors));
        Assert.Equal(run.Clock.Now, run.SavedCheckTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 检查期间关闭开关或取消会话时不再自动下载(bool cancel)
    {
        using var run = new UpdateRun();
        run.OnCheck = () =>
        {
            if (cancel) run.Session.Cancel();
            else run.Settings.AutoDownloadUpdates = false;
        };
        Assert.False(await run.Coordinator.TryRunAsync());
        Assert.Equal(0, run.Downloads);
        Assert.Equal(cancel ? UpdatePhase.Cancelled : UpdatePhase.Available, run.Session.Phase);
        if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(run.Errors));
    }

    [Fact]
    public async Task 下载回调抛出的异常由后台协调器记录()
    {
        using var run = new UpdateRun { DownloadCallbackFailure = new IOException("测试下载准备失败") };
        Assert.False(await run.Coordinator.TryRunAsync());
        Assert.Same(run.DownloadCallbackFailure, Assert.Single(run.Errors));
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class UpdateRun : IUpdateService, IDisposable
    {
        private static readonly Uri Origin = new("https://example.invalid");
        private static readonly UpdateRelease Release = new(new Version(1, 4, 0), "更新说明", Origin, new("安装包", Origin, 100, null), null);
        private static readonly DownloadedUpdate Downloaded = new(Release.Version, "已校验安装包", "摘要");
        public readonly AppSettings Settings = new();
        public readonly TestClock Clock = new();
        public readonly UpdateSession Session;
        public readonly AutoUpdateCoordinator Coordinator;
        public readonly List<Exception> Errors = [];
        public bool Installed = true;
        public bool Active = true;
        public bool Available = true;
        public bool Cached;
        public bool FailDownload;
        public Exception? Failure;
        public Exception? DownloadCallbackFailure;
        public UpdatePhase? PhaseOverride;
        public Action? OnCheck;
        public DateTimeOffset? SavedCheckTime;
        public int Checks;
        public int Downloads;

        public UpdateRun()
        {
            Session = new(this, new Version(1, 3, 5),
                (_, _) => Task.FromResult(new UpdateCacheState(Cached ? Downloaded : null, null)));
            Coordinator = new(Settings, () => Installed, () => Active, () => PhaseOverride ?? Session.Phase,
                () => PhaseOverride is UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Installing or UpdatePhase.WaitingForExit || Session.IsBusy,
                (_, next) => { next.Apply(Settings); SavedCheckTime = Settings.LastAutoUpdateCheckUtc; }, Session.CheckAsync,
                () => DownloadCallbackFailure is null ? Session.DownloadAsync("缓存") : Task.FromException<UpdatePhase?>(DownloadCallbackFailure),
                () => Session.Error, Errors.Add, Clock);
        }

        public Task<UpdateRelease?> CheckAsync(Version version, CancellationToken token)
        {
            Checks++;
            OnCheck?.Invoke();
            return Failure is not null && !FailDownload
                ? Task.FromException<UpdateRelease?>(Failure)
                : Task.FromResult(Available ? Release : null);
        }

        public Task<DownloadedUpdate> DownloadAsync(UpdateRelease release, string directory, IProgress<UpdateProgress>? progress, CancellationToken token)
        {
            Downloads++;
            return Failure is not null && FailDownload ? Task.FromException<DownloadedUpdate>(Failure) : Task.FromResult(Downloaded);
        }

        public void Dispose() => Session.Dispose();
    }
}
