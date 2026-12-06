using System.Collections.Concurrent;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class SavedWifiProfileReaderTests
{
    [Fact]
    public async Task 单条详情失败后仍按配置列表顺序返回成功项()
    {
        var commands = new ProfileRunner(["首项", "异常项", "末项"], (name, _) => Task.FromResult(name switch
        {
            "异常项" => new SystemCommandResult(5, "访问被拒绝"),
            _ => ProfileDetail(name)
        }));

        var result = await new NetshWifiClient(commands).GetSavedProfilesAsync();

        Assert.True(result.Success);
        Assert.Equal(new[] { "首项", "末项" }, result.Profiles.Select(profile => profile.Ssid));
        Assert.Equal(1, result.SkippedCount);
        Assert.Contains("访问被拒绝", result.Warning);
    }

    [Fact]
    public async Task 全部详情无法读取时返回失败且报告实际跳过数()
    {
        var commands = new ProfileRunner(["无权限", "缺少字段"], (name, _) =>
            Task.FromResult(name == "无权限" ? new SystemCommandResult(5, "访问被拒绝") : new(0, "无 SSID 字段")));

        var result = await new NetshWifiClient(commands).GetSavedProfilesAsync();

        Assert.False(result.Success);
        Assert.Empty(result.Profiles);
        Assert.Equal(2, result.SkippedCount);
        Assert.Contains("访问被拒绝", result.Error);
    }

    [Fact]
    public async Task 详情查询最多四路并发且结果顺序独立于完成顺序()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var names = new[] { "A", "B", "C", "D", "E" };
        var pending = names.ToDictionary(name => name, _ => new TaskCompletionSource<SystemCommandResult>(
            TaskCreationOptions.RunContinuationsAsynchronously));
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fifthStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var commands = new ProfileRunner(names, (name, token) =>
        {
            if (Interlocked.Increment(ref started) == 4) fourStarted.SetResult();
            if (name == "E") fifthStarted.SetResult();
            return pending[name].Task.WaitAsync(token);
        });
        var reading = new NetshWifiClient(commands).GetSavedProfilesAsync(timeout.Token);
        try
        {
            await fourStarted.Task.WaitAsync(timeout.Token);
            Assert.False(fifthStarted.Task.IsCompleted);
            pending["D"].SetResult(ProfileDetail("D"));
            await fifthStarted.Task.WaitAsync(timeout.Token);
            foreach (var name in new[] { "E", "C", "B", "A" }) pending[name].SetResult(ProfileDetail(name));

            var result = await reading.WaitAsync(timeout.Token);
            Assert.True(result.Success);
            Assert.Equal(names, result.Profiles.Select(profile => profile.Ssid));
        }
        finally
        {
            await timeout.CancelAsync();
        }
    }

    [Fact]
    public async Task 取消进行中的查询后不启动队列中的命令()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var commands = new ProfileRunner(["A", "B", "C", "D", "E"], async (_, token) =>
        {
            if (Interlocked.Increment(ref started) == 4) fourStarted.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return ProfileDetail("已取消");
        });
        var reading = new NetshWifiClient(commands).GetSavedProfilesAsync(cancellation.Token);
        await fourStarted.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(4, commands.DetailCalls.Count);
        Assert.DoesNotContain("E", commands.DetailCalls);
    }

    [Fact]
    public async Task 原生返回部分结果时直接使用且不会运行回退命令()
    {
        var nativeResult = new SavedWifiProfileInventory(true, [new("原生配置", "原生网络")], SkippedCount: 1);
        var commands = new ProfileRunner(["回退配置"], (name, _) => Task.FromResult(ProfileDetail(name)));
        var client = new WifiClient(fallback: new NetshWifiClient(commands),
            nativeProfileReader: new NativeReader(_ => nativeResult));

        Assert.Same(nativeResult, await client.GetSavedProfilesAsync());
        Assert.Equal(0, commands.ListCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 原生读取失败或异常时使用回退配置(bool throws)
    {
        var commands = new ProfileRunner(["回退配置"], (name, _) => Task.FromResult(ProfileDetail(name)));
        var client = new WifiClient(fallback: new NetshWifiClient(commands),
            nativeProfileReader: new NativeReader(_ => throws
                ? throw new InvalidOperationException("WLAN 服务异常") : new(false, [], "未找到无线接口")));

        var result = await client.GetSavedProfilesAsync();

        Assert.True(result.Success);
        Assert.Equal("回退配置", Assert.Single(result.Profiles).Ssid);
    }

    [Fact]
    public async Task 取消原生读取时不启动回退命令()
    {
        using var cancellation = new CancellationTokenSource();
        var commands = new ProfileRunner(["回退配置"], (name, _) => Task.FromResult(ProfileDetail(name)));
        var client = new WifiClient(fallback: new NetshWifiClient(commands),
            nativeProfileReader: new NativeReader(token =>
            {
                Assert.Equal(cancellation.Token, token);
                cancellation.Cancel();
                return new(false, []);
            }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSavedProfilesAsync(cancellation.Token));
        Assert.Equal(0, commands.ListCalls);
    }

    [Fact]
    public void 原生XML优先使用UTF8字节并保留SSID首尾空格()
    {
        var profile = NativeWifiScanner.ParseProfileXml("配置名称",
            ProfileXml("<hex>20E7BD91F09F988020</hex><name>备用名称</name>", "WPA2PSK"));

        Assert.Equal(new SavedWifiProfile("配置名称", " 网😀 ", "WPA2-Personal"), profile);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<hex>ZZ</hex>")]
    [InlineData("<hex>FF</hex>")]
    public void 原生XML缺少有效十六进制SSID时保留文本名称(string hex)
    {
        var profile = NativeWifiScanner.ParseProfileXml("配置", ProfileXml(hex + "<name> 网络 </name>"));

        Assert.Equal(" 网络 ", profile?.Ssid);
    }

    [Theory]
    [InlineData("open", "Open")]
    [InlineData("WPAPSK", "WPA-Personal")]
    [InlineData("WPA2PSK", "WPA2-Personal")]
    [InlineData("WPA3SAE", "WPA3-Personal")]
    [InlineData("WPA", "WPA-Enterprise")]
    [InlineData("WPA2", "WPA2-Enterprise")]
    [InlineData("WPA3", "WPA3-Enterprise")]
    [InlineData("WPA3ENT", "WPA3-Enterprise")]
    [InlineData("WPA3ENT192", "WPA3-Enterprise 192-bit")]
    [InlineData("其他认证", "其他认证")]
    public void 原生XML认证方式映射且保留未知值(string authentication, string expected)
    {
        var profile = NativeWifiScanner.ParseProfileXml("配置", ProfileXml("<name>网络</name>", authentication));

        Assert.Equal(expected, profile?.Authentication);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("", "<hex>FF</hex>")]
    [InlineData("<!DOCTYPE WLANProfile [<!ENTITY wifi '网络'>]>", "<name>&wifi;</name>")]
    public void 原生XML拒绝DTD和缺失的SSID(string prefix, string ssidElements)
    {
        Assert.Null(NativeWifiScanner.ParseProfileXml("配置", prefix + ProfileXml(ssidElements)));
    }

    private static string ProfileXml(string ssidElements, string authentication = "open") =>
        $"""
        <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
            <name>配置</name>
            <SSIDConfig><SSID>{ssidElements}</SSID></SSIDConfig>
            <MSM><security><authEncryption><authentication>{authentication}</authentication></authEncryption></security></MSM>
        </WLANProfile>
        """;

    private static SystemCommandResult ProfileDetail(string ssid) => new(0,
        $"SSID name : \"{ssid}\"\nAuthentication : WPA2-Personal");

    private sealed class ProfileRunner(string[] names, Func<string, CancellationToken, Task<SystemCommandResult>> readDetail)
        : ISystemCommandRunner
    {
        public int ListCalls { get; private set; }
        public ConcurrentQueue<string> DetailCalls { get; } = new();

        public Task<SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal("netsh.exe", fileName);
            if (arguments.Count == 3)
            {
                ListCalls++;
                Assert.Equal(new[] { "wlan", "show", "profiles" }, arguments);
                return Task.FromResult(new SystemCommandResult(0, string.Join('\n', names.Select(name => $"All User Profile : {name}"))));
            }

            var argument = Assert.Single(arguments.Skip(3));
            Assert.StartsWith("name=", argument);
            var name = argument[5..];
            DetailCalls.Enqueue(name);
            return readDetail(name, cancellationToken);
        }
    }

    private sealed class NativeReader(Func<CancellationToken, SavedWifiProfileInventory> read) : INativeWifiProfileReader
    {
        public SavedWifiProfileInventory GetSavedProfiles(CancellationToken cancellationToken) => read(cancellationToken);
    }
}
