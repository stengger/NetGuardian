using System.ComponentModel;
using System.IO;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class TrafficRunTests : IDisposable
{
    private static readonly DateTimeOffset Start = new((DateTimeOffset.UtcNow.UtcTicks / TimeSpan.TicksPerMinute - 5) * TimeSpan.TicksPerMinute,TimeSpan.Zero);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ng-traffic-run-");
    private readonly Guid _session = Guid.NewGuid();
    private readonly FakeTrace _source = new();
    private readonly CancellationTokenSource _token = new();
    private int _ticks, _jump;
    private TrafficJournal Journal => new(_temp.FullName, () => Start.AddSeconds(_ticks + _jump));
    private TrafficMinuteStore History => new(_temp.FullName);
    private TrafficRun Create(Action<int>? after = null) => new(Journal,History)
    {
        Open = callback => { _source.Send = callback; return _source; },
        Clock = () => Start.AddSeconds(_ticks + _jump),
        Tick = () => 1000L * _ticks,
        Find = pid => new(new(pid,Start.UtcTicks),"只有本机能看"),
        Delay = token =>
        {
            _source.Send!(new(Start.AddSeconds(_ticks).AddMilliseconds(20), 12345, 10, 100));
            _source.Send!(new(Start.AddSeconds(_ticks).AddMilliseconds(80), 12345, 43, 50));
            _ticks++;
            after?.Invoke(_ticks);
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    };

    [Fact]
    public async Task 限时结束排空延迟事件且明细与分钟都不保存名称()
    {
        var run = Create();
        await run.RunAsync(_session, 12, _token.Token);
        Assert.Equal(TrafficState.Expired,run.State);
        Assert.Equal(1, _source.Closed);
        Assert.True(run.MinutesSaved);
        Assert.Equal(12,run.Saved);
        Assert.Equal(12,Journal.Read(_session).Rows.Length);
        Assert.Equal(1200,Assert.Single(Assert.Single(History.Read().Minutes).Apps).Sent);
        Assert.Equal("只有本机能看",run.Live!.Names[1]);
        Assert.All(_temp.GetFiles(), file => Assert.DoesNotContain("只有本机能看",File.ReadAllText(file.FullName)));
    }

    [Fact]
    public async Task 手动撤销保留已测整秒且不会再启跟踪()
    {
        var run = Create(n => { if (n == 6) _token.Cancel(); });
        await run.RunAsync(_session, 60, _token.Token);
        Assert.Equal(TrafficState.Stopped,run.State);
        Assert.Equal(6,run.Saved);
        var second = Create();
        await second.RunAsync(_session,60,_token.Token);
        Assert.Equal(TrafficState.Stopped,second.State);
        Assert.Equal(1,_source.Closed);
        Assert.Equal(6,Journal.Read().Rows.Length);
    }

    [Theory]
    [InlineData(5, "Denied")]
    [InlineData(183, "Unavailable")]
    public async Task 创建跟踪失败时不写伪零值(int code, string state)
    {
        var run = Create();
        run.Open = _ => throw new Win32Exception(code);
        await run.RunAsync(_session,60,_token.Token);
        Assert.Equal(state,run.State.ToString());
        Assert.Equal(0,_source.Closed);
        Assert.Empty(Journal.Read().Rows);
        Assert.Null(run.Live);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task 掉事件回拨或关闭失败时不保留未经证实的一轮(int reason)
    {
        var run = Create(n =>
        {
            if (n != 12) return;
            if (reason == 0) _source.Lost = true;
            if (reason == 1) _jump -= 2;
            if (reason == 2) _source.StoppedCleanly = false;
            if (reason == 3) _source.Send!(new(Start,42,10,80));
        });
        await run.RunAsync(_session,15,_token.Token);
        Assert.Equal(reason switch {1 => TrafficState.ClockChanged, 2 => TrafficState.NotReleased,
            _ => TrafficState.Lost}, run.State);
        Assert.Equal(1,_source.Closed);
        Assert.Empty(History.Read().Minutes);
        Assert.Empty(Journal.Read().Rows);
        Assert.Null(run.Live);
    }

    [Fact]
    public async Task 磁盘失败与有效采样分开报告()
    {
        var run = Create();
        run.Write = (_,_) => throw new IOException();
        await run.RunAsync(_session,10,_token.Token);
        Assert.Equal(0,run.Saved);
        Assert.True(run.SaveFailed);
        Assert.Equal(1,_source.Closed);
        Assert.Empty(Journal.Read().Rows);
        Assert.NotNull(run.Live);
    }

    [Fact]
    public async Task 慢写不得阻塞撤销与关闭自有跟踪()
    {
        var run = Create();
        using var release = new ManualResetEventSlim(false);
        run.Write = (_,_) => { if (!release.Wait(10000)) throw new IOException(); };
        var work = Task.Run(() => run.RunAsync(_session,75,_token.Token));
        try
        {
            await _source.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1,_source.Closed);
        }
        finally { release.Set(); await work; }
        Assert.True(run.SaveFailed);
    }

    [Fact]
    public async Task 健康检查期间同时停止不能误报为事件丢失()
    {
        var run = Create();
        _source.OnQuery = () => { if (_ticks == 8) _token.Cancel(); };
        await run.RunAsync(_session, 30, _token.Token);
        Assert.Equal(TrafficState.Stopped,run.State);
        Assert.Equal(8,run.Saved);
        Assert.Equal(1,_source.Closed);
    }

    [Fact]
    public async Task 系统挂起超过缓冲窗口不能把未观察的整秒补成零()
    {
        var run = Create(n => { if (n == 9) _ticks += 25; });
        await run.RunAsync(_session, 40, _token.Token);
        Assert.Equal("Interrupted",run.State.ToString());
        Assert.Equal(1,_source.Closed);
        Assert.Empty(Journal.Read().Rows);
        Assert.Empty(History.Read().Minutes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 关闭同步或异步失败都应排空写入并阻止重复跟踪(bool sync)
    {
        var run = Create(n => { if (n == 12) _token.Cancel(); });
        _source.FailClose = sync;
        await run.RunAsync(_session,60,_token.Token);
        Assert.Equal(TrafficState.NotReleased,run.State);
        Assert.Equal(1,_source.Closed);
        Assert.Equal(0,run.Saved);
        Assert.Empty(Journal.Read().Rows);
        Assert.Empty(History.Read().Minutes);
    }

    [Fact]
    public async Task 创建后读取时间失败仍须关闭自有跟踪()
    {
        var run = new TrafficRun(Journal,History)
        {
            Open = _ => _source,
            Clock = () => throw new InvalidOperationException()
        };
        await run.RunAsync(_session,10,_token.Token);
        Assert.Equal(1,_source.Closed);
        Assert.Equal(TrafficState.Unavailable,run.State);
    }

    public void Dispose() { _token.Dispose(); _temp.Delete(true); }

    private sealed class FakeTrace : ITrafficTrace
    {
        public int Closed;
        public bool Lost { get; set; }
        public bool StoppedCleanly { get; set; } = true;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<NetworkSendReceive>? Send;
        public Action? OnQuery;
        public bool Healthy(bool flush = false)
        {
            OnQuery?.Invoke();
            return !Lost && Closed == 0;
        }
        public bool? FailClose;
        public ValueTask DisposeAsync()
        {
            Closed++;
            Finished.TrySetResult();
            if (FailClose == true) throw new IOException();
            if (FailClose == false) return ValueTask.FromException(new IOException());
            return default;
        }
    }
}
