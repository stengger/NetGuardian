using Xunit;

namespace NetGuardian.App.Tests;

// WindowChrome 使用进程级 WPF 属性描述器，真实窗口测试不能并发创建 HWND。
[CollectionDefinition("WPF 桌面", DisableParallelization = true)]
public sealed class DesktopTestCollection : ICollectionFixture<DesktopSessionFixture>
{
    internal const string MutexName = @"Local\NetGuardian.App.Tests.WpfDesktop";
}

// xUnit 的集合串行只在本进程有效。不同构建目录的测试宿主也会共享同一 Windows 会话的焦点。
public sealed class DesktopSessionFixture : IAsyncLifetime
{
    private readonly TaskCompletionSource _acquired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _finished = new();
    private Task _owner = Task.CompletedTask;

    public Task InitializeAsync()
    {
        // 集合的初始化和清理可能在不同线程。互斥量必须由取得它的线程释放。
        _owner = Task.Factory.StartNew(HoldSession, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return _acquired.Task;
    }

    private void HoldSession()
    {
        try
        {
            using var mutex = new Mutex(false, DesktopTestCollection.MutexName);
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromMinutes(45)))
                    throw new TimeoutException("等待同一 Windows 会话内的另一组 WPF 桌面测试结束超时。");
            }
            catch (AbandonedMutexException)
            {
                // 上个宿主异常退出后，当前线程已取得锁。测试窗口和输入状态均在本进程独立创建。
            }
            try
            {
                _acquired.SetResult();
                _finished.Wait();
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception error)
        {
            if (!_acquired.TrySetException(error)) throw;
        }
    }

    public async Task DisposeAsync()
    {
        _finished.Set();
        try { await _owner; }
        finally { _finished.Dispose(); }
    }
}

[Collection("WPF 桌面")]
public sealed class DesktopSessionTests
{
    [Fact]
    public void 桌面集合执行期间其他线程不能取得会话锁()
    {
        using var contender = new Mutex(false, DesktopTestCollection.MutexName);
        if (!contender.WaitOne(0)) return;
        contender.ReleaseMutex();
        Assert.Fail("桌面测试集合未持有跨进程会话锁。");
    }
}
