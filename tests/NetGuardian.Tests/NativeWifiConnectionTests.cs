using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class NativeWifiConnectionTests
{
    [Fact]
    public async Task Windows明确连接失败时直接报告原因且不能再次发送回退连接()
    {
        var native = new FakeNativeConnector
        {
            ConnectionFailureIsFinal = true,
            LastConnectionFailure = "特定的网络不可用。"
        };
        var fallback = new FakeWifiClient();
        fallback.ConnectSucceedsFor.Add("目标网络");
        var client = new WifiClient(native, fallback);

        Assert.False(await client.ConnectAsync("目标网络"));
        Assert.Equal("特定的网络不可用。", client.LastConnectionFailure);
        Assert.Empty(fallback.ConnectAttempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 含星号的系统配置可精确原生连接但不能回退到命令行(bool accepted)
    {
        var native = new FakeNativeConnector { Accepted = accepted };
        var fallback = new FakeWifiClient();
        var client = new WifiClient(native, fallback);
        Assert.Equal(accepted, await client.ConnectForRecoveryAsync("无线 2", "Guest*5G", "Guest*5G",
            () => true, _ => Task.FromResult(true), CancellationToken.None));
        Assert.Equal("Guest*5G", native.LastProfile);
        Assert.Empty(fallback.ConnectAttempts);
    }

    [Fact]
    public async Task 驱动就绪时出口已经变化不提交原生连接或回退()
    {
        var native = new FakeNativeConnector { Accepted = true };
        var fallback = new FakeWifiClient { CurrentSsid = "用户主动连接", ConnectedAdapterName = "无线 2" };
        var client = new WifiClient(native, fallback);
        var issued = 0;
        Assert.False(await client.ConnectForRecoveryAsync("无线 2", "保存的 B", "B", () => { issued++; return true; },
            async token => (await fallback.GetConnectionInfoAsync(token)).Ssid == "原网络", CancellationToken.None));
        Assert.Equal(0, issued);
        Assert.Null(native.LastProfile);
        Assert.Empty(fallback.ConnectAttempts);
    }

    [Fact]
    public async Task 原生连接运行中取消须传递令牌并等待收尾且不回退()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var native = new FakeNativeConnector { Handler = token =>
        {
            entered.TrySetResult();
            release.Wait();
            token.ThrowIfCancellationRequested();
            return true;
        }};
        var fallback = new FakeWifiClient();
        var client = new WifiClient(native, fallback);
        var connection = client.ConnectAsync("备用", cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        try { Assert.False(connection.IsCompleted); }
        finally { release.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection);
        Assert.Equal(cancellation.Token, native.LastToken);
        Assert.Empty(fallback.ConnectAttempts);
    }

    [Fact]
    public async Task 原生及回退都失败时保留错误码且后续成功清除错误()
    {
        var native = new FakeNativeConnector { LastNativeError = 5 };
        var client = new WifiClient(native, new FakeWifiClient());
        Assert.False(await client.ConnectAsync("备用"));
        Assert.Contains("5", client.LastConnectionFailure);
        native.Accepted = true;
        Assert.True(await client.ConnectAsync("备用"));
        Assert.Null(client.LastConnectionFailure);
    }

    [Fact]
    public async Task 原生接口异常时允许命令行回退()
    {
        var native = new FakeNativeConnector { Failure = new DllNotFoundException("原生接口不可用") };
        var fallback = new FakeWifiClient();
        fallback.ConnectSucceedsFor.Add("备用");
        var client = new WifiClient(native, fallback);
        Assert.True(await client.ConnectAsync("备用"));
        Assert.Equal(new[] { "备用" }, fallback.ConnectAttempts);
    }

    [Fact]
    public async Task 原生请求接受中文配置后不重复调用命令行()
    {
        var native = new FakeNativeConnector { Accepted = true };
        var fallback = new FakeWifiClient();
        var client = new WifiClient(native, fallback);
        Assert.True(await client.ConnectProfileAsync("实验室 配置", "8b304北"));
        Assert.Equal("实验室 配置", native.LastProfile);
        Assert.Empty(fallback.ConnectAttempts);
        Assert.Null(client.LastConnectionFailure);
    }

    [Fact]
    public async Task 原生请求未接受时才回退到保存配置连接()
    {
        var native = new FakeNativeConnector();
        var fallback = new FakeWifiClient();
        fallback.ConnectSucceedsFor.Add("备用");
        var client = new WifiClient(native, fallback);
        Assert.True(await client.ConnectAsync("备用"));
        Assert.Equal(new[] { "备用" }, fallback.ConnectAttempts);
    }

    [Fact]
    public async Task 已取消的连接不能发起原生或回退请求()
    {
        var native = new FakeNativeConnector { Accepted = true };
        var fallback = new FakeWifiClient();
        var client = new WifiClient(native, fallback);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync("备用", cancellation.Token));
        Assert.Null(native.LastProfile);
        Assert.Empty(fallback.ConnectAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 自动连接原生拒绝后撤权或换网禁止命令行回退(bool routeChanged)
    {
        var allowed = true;
        var fallback = new FakeWifiClient { CurrentSsid = "A" };
        var original = await fallback.GetConnectionInfoAsync();
        var native = new FakeNativeConnector
        {
            Handler = _ =>
            {
                if (routeChanged) fallback.CurrentSsid = "用户网络";
                else allowed = false;
                return false;
            }
        };
        var client = new WifiClient(native, fallback);
        Assert.False(await client.ConnectForRecoveryAsync("Wi-Fi", "保存的 B", "B", () => allowed,
            async token => await fallback.GetConnectionInfoAsync(token) == original, CancellationToken.None));
        Assert.Equal("保存的 B", native.LastProfile);
        Assert.Empty(fallback.ConnectAttempts);
        Assert.Equal(routeChanged, allowed);
        Assert.Equal("A", original.Ssid);
    }

    [Fact]
    public async Task 自动连接回退复核后才再次检查策略且允许正常连接()
    {
        var fallback = new FakeWifiClient { ConnectedAdapterName = "无线 2" };
        fallback.ConnectSucceedsFor.Add("B");
        var native = new FakeNativeConnector();
        var client = new WifiClient(native, fallback);
        var order = new List<string>();
        Assert.True(await client.ConnectForRecoveryAsync("无线 2", "保存的 B", "B", () =>
        {
            order.Add("授权");
            return true;
        }, _ =>
        {
            order.Add("出口");
            return Task.FromResult(true);
        }, CancellationToken.None));
        Assert.Equal(["出口", "授权", "出口", "授权"], order);
        Assert.Equal("无线 2", native.RequestedAdapter);
        Assert.Equal([("保存的 B", "B")], fallback.ProfileConnectAttempts);
        Assert.Equal(["无线 2"], fallback.TargetedConnectAdapters);
    }

    private sealed class FakeNativeConnector : INativeWifiConnector
    {
        public string? RequestedAdapter { get; private set; }
        public bool TryConnectProfile(string profileName, string? adapterName, Func<bool> beforeWrite, CancellationToken token)
        {
            RequestedAdapter = adapterName;
            return beforeWrite() && TryConnectProfile(profileName, token);
        }

        public bool ConnectionFailureIsFinal { get; set; }
        public string? LastConnectionFailure { get; set; }
        public bool Accepted { get; set; }
        public uint? LastNativeError { get; set; }
        public Exception? Failure { get; set; }
        public string? LastProfile { get; private set; }
        public Func<CancellationToken, bool>? Handler { get; set; }
        public CancellationToken LastToken { get; private set; }
        public bool TryConnectProfile(string profileName, CancellationToken cancellationToken = default)
        {
            LastToken = cancellationToken;
            LastProfile = profileName;
            if (Handler is not null) return Handler(cancellationToken);
            if (Failure is not null) throw Failure;
            return Accepted;
        }
    }
}
