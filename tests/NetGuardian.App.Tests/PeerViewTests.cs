using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Coordinator;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;
using NetGuardian.Core.PeerDiagnostics;
using Wpf.Ui.Appearance;
using Xunit;
using Frame = NetGuardian.Core.PeerDiagnostics.Frame;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerViewTests
{
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public async Task 实际循环区分跨秒突发与探测并在断档后重建基线()
    {
        long ms = 0;
        int index = 0;
        var samples = new List<TimedSample>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sampler = new PeerSampler(null, null)
        {
            Milliseconds = () => ms,
            Wait = (delay, _) => { ms += delay; return Task.CompletedTask; },
            ProbeCounter = () => null, // 这个序列仅描述相邻的常规快照。
            Counter = () => ++index switch
            {
                4 => null,
                6 => new("a", 0, 1, null, ExitKind.Ethernet, null),
                7 => new("b", 0, 100, null, ExitKind.Ethernet, null),
                _ => new("a", 0, index == 1 ? 0 : index == 2 ? 10 : 13_500_010, null, ExitKind.Ethernet, null)
            },
            Probe = (target, _) =>
            {
                if (index == 2 && target.Equals(IPAddress.Loopback))
                {
                    ms += 750;
                    return Task.FromResult((IPStatus.TimedOut, 0));
                }
                if (index == 3) throw new PingException("测试");
                return Task.FromResult((index == 4 ? IPStatus.DestinationHostUnreachable :
                    index == 5 ? IPStatus.TtlExpired : IPStatus.Success, 0));
            },
            FirstTarget = IPAddress.Loopback, SecondTarget = IPAddress.Parse("127.0.0.2")
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sampler.RunTimedAsync(sample =>
        {
            samples.Add(sample);
            if (samples.Count == 7) stop.Cancel();
            return Task.CompletedTask;
        }, stop.Token));
        var slow = samples[1];
        Assert.Equal(10L, slow.Reading.Up);
        Assert.Equal(ProbeOutcome.TimedOut, slow.PublicA.Outcome);
        Assert.Equal(-1, slow.Reading.PublicA);
        Assert.Equal(new SampleWindow(1000, 1750), slow.PublicA.Window);
        Assert.False(slow.Traffic!.Value.Overlaps(slow.PublicA.Window!.Value));
        Assert.True(samples[2].Traffic!.Value.Overlaps(slow.PublicA.Window.Value));
        Assert.Equal(13_500_000L, samples[2].Reading.Up);
        Assert.Equal(ProbeOutcome.Failed, samples[2].PublicA.Outcome);
        Assert.Null(samples[2].Reading.PublicA);
        Assert.Equal(ProbeOutcome.Unreachable, samples[3].PublicA.Outcome);
        Assert.Equal(ProbeOutcome.OtherStatus, samples[4].PublicA.Outcome);
        Assert.Equal(0, slow.PublicB.RttMs);
        Assert.Equal(new SampleWindow(1750, 1750), slow.PublicB.Window);
        Assert.All(samples, s => Assert.Equal(ProbeOutcome.NotSent, s.Gateway.Outcome));
        foreach (int i in new[] { 0, 3, 4, 5, 6 })
        {
            Assert.Null(samples[i].Reading.Up);
            Assert.Null(samples[i].Traffic);
        }
    }

    [Fact]
    public async Task 本机采样使用回环目标验证计时流量和取消()
    {
        var sampler = new PeerSampler(null, null) { FirstTarget = IPAddress.Loopback, SecondTarget = IPAddress.Loopback };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var samples = new List<Reading>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sampler.RunAsync(sample =>
        {
            samples.Add(sample);
            if (samples.Count == 3) timeout.Cancel();
            return Task.CompletedTask;
        }, timeout.Token));
        Assert.Equal(3, samples.Count);
        Assert.All(samples, s =>
        {
            Assert.True(s.PublicA >= 0 && s.PublicB >= 0);
            Assert.Equal(AppState.Unknown, s.App);
            Assert.True(s.Delay >= 0);
        });
        Assert.Null(samples[0].Down);
        Assert.NotNull(samples[2].Down);
        Assert.InRange(samples[2].Cpu!.Value, 0, 100);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public async Task 真实配对入口确认后可标记停止撤销并关闭端口(ApplicationTheme theme)
    {
        var directory = Directory.CreateTempSubdirectory("ng-peer-pair-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var port = DirectTestPort.Find();
        var remote = new DirectSession(new DeviceStore(Path.Combine(directory.FullName, "other")),
            () => new(DateTimeOffset.UtcNow, ExitKind.Wireless, 2, 1, 16, 19, 84, 1000, 35000, 20, 5), port)
            { Progress = () => new(true, 123, 120) };
        Task? remoteTask = null;
        try
        {
            DesktopFixture.Run(window =>
            {
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.DirectPort = port;
                view.LocalAddresses = () => ["127.0.0.1"];
                view.SampleSource = async (publish, token) =>
                {
                    while (true)
                    {
                        await publish(new(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 2, 12, 21, null, 4096, 3072, 40, 6));
                        await Task.Delay(500, token);
                    }
                };
                view.Initialize(directory.FullName, null);
                DesktopFixture.ShowPage(window, "PeerToolsTab");
                DesktopFixture.Layout(window, 1180, 760);
                using var frames = new UiTransitionWait.FrameRequests(window);
                try
                {
                    Click(view.Invite);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Output.Text.StartsWith("NG1/"), 5000), view.Notice.Text);
                    var invite = view.Output.Text;
                    remoteTask = Task.Run(() => remote.RunAsync(false, invite, null, timeout.Token));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.CheckCode.Text.Length == 6 && remote.Status.Code != null, 4500));
                    Assert.Empty(view.Output.Text);
                    Assert.Equal(remote.Status.Code, view.CheckCode.Text);
                    Assert.True(remote.Confirm(view.CheckCode.Text, true));
                    Click(view.Accept);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.PeerText.Text.Contains("84%"), 4500),
                        $"回环端口 {port}，对端阶段 {remote.Status.Phase}，详情 {remote.LastDetail}，{view.Notice.Text}");
                    var localCoverage = Assert.IsType<TextBlock>(view.FindName("LocalCoverage"));
                    var peerCoverage = Assert.IsType<TextBlock>(view.FindName("PeerCoverage"));
                    Assert.True(UiTransitionWait.UntilFrame(() => peerCoverage.Text.Contains("已写入 #120") &&
                        peerCoverage.Text.Contains("时钟偏差"), 4000), peerCoverage.Text);
                    Assert.Contains("直连", peerCoverage.Text);
                    Assert.Contains("对端采样中", peerCoverage.Text);
                    Assert.DoesNotContain("时钟偏差", localCoverage.Text);
                    Assert.DoesNotContain("已写入 #120（", peerCoverage.Text);
                    view.McpRead.IsChecked = true;
                    view.McpControl.IsChecked = true;
                    using (var ai = new PeerMcpTests.Session())
                    {
                        Assert.True(UiTransitionWait.UntilFrame(() => view.Rolling.IsEnabled, 1500));
                        var status = ai.Call("get_status");
                        Assert.Contains("\"wifiPercent\":84", status);
                        Assert.Contains("\"peerSamplingConfirmed\":true", status);
                        Assert.Contains("\"peerSavingConfirmed\":true", status);
                        Assert.DoesNotContain(invite, status);
                        Assert.DoesNotContain("127.0.0.1", status);
                        ai.Call("stop_sampling", error: true);
                        ai.Call("start_sampling", error: true);
                    }
                    view.McpRead.IsChecked = false;
                    Assert.True(view.IsSamplingActive);
                    Click(view.Stutter);
                    Assert.Contains("待保存", view.Progress.Text);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"peer-live-{theme}.png");
                    Click(view.Monitor);
                    Assert.True(UiTransitionWait.UntilFrame(() => remote.LastStop?.Progress.Sampling == false, 3000),
                        "对端应明确收到停止报告");
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Trusted.Items.Count == 1 && view.Monitor.IsEnabled, 3000));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 1, 4000), view.Notice.Text);
                    Assert.Single(view.History.Items);
                    Click(view.Open);
                    Assert.Contains("不完整", view.Source.Text);
                    view.Devices.IsExpanded = true;
                    view.Scroll.ScrollToEnd();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"peer-trust-{theme}.png");
                    Click(view.Forget);
                    Assert.Empty(view.Trusted.Items);
                }
                finally { view.Shutdown(); }
            }, theme);
        }
        finally
        {
            timeout.Cancel();
            try { if (remoteTask != null) await remoteTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException) { }
            directory.Delete(true);
        }
        using var released = new TcpListener(IPAddress.Loopback, port);
        released.Start();
        released.Stop();
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false, 1180)]
    [InlineData(ApplicationTheme.Dark, false, 1180)]
    [InlineData(ApplicationTheme.Dark, true, 960)]
    [InlineData(ApplicationTheme.Light, true, 960)]
    public void 双端诊断页面从实际导航进入并回放隔离片段(ApplicationTheme theme, bool english, int width)
    {
        var directory = Directory.CreateTempSubdirectory("ng-peer-ui-");
        try
        {
            var at = DateTimeOffset.UtcNow;
            var frames = Enumerable.Range(-20, 31).Select(i => new Frame(
                new(at.AddSeconds(i), ExitKind.Wireless, 2, 3, 21, 28, 80, 434000, 189000, 36, 2, AppState.Responsive),
                new(new(at.AddSeconds(i), ExitKind.Ethernet, 1, 1, 14, 25, null, 300000, 580000, 48, 7, AppState.Responsive),
                    53, new(2, 30), new(0, 30), false))).ToArray();
            var clip = new Clip(at, Marker.Stutter, frames);
            new ClipStore(Path.Combine(directory.FullName, "clips")).Save(clip);
            DesktopFixture.Run(window =>
            {
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, labels);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["192.0.2.8"];
                view.Initialize(directory.FullName, null);
                view.SetLanguage(english);
                PanelNavigationPresenter.Show(window, "PeerToolsTab", labels);
                window.MinWidth = width;
                window.MinHeight = 560;
                DesktopFixture.Layout(window, width, english ? 560 : 760);
                UiTransitionWait.Settle(window);
                Assert.True(view.IsVisible && view.Monitor.IsEnabled && !view.Stutter.IsEnabled);
                Assert.True(view.Open.IsEnabled);
                DesktopFixture.Save(window, $"peer-empty-{theme}-{english}.png");
                Click(view.Open);
                UiTransitionWait.Settle(window);
                Assert.Contains("2/30", view.Transport.Text);
                Assert.Equal(20, view.Seek.Value);
                Assert.Contains("53 ms", view.Transport.Text);
                Assert.Contains(english ? "Clock" : "时钟", view.Transport.Text);
                Assert.True(view.Seek.ActualWidth > 60);
                Assert.True(view.Scroll.ExtentWidth <= view.Scroll.ViewportWidth + 1);
                DesktopFixture.Save(window, $"peer-replay-{theme}-{english}.png");
                view.ShowClip(clip.Compare(clip), true);
                Assert.DoesNotContain("53 ms", view.Transport.Text);
                view.Seek.Value = 0;
                Click(view.Play);
                PanelNavigationPresenter.Show(window, "SettingsPanel", labels);
                Assert.Equal(english ? "Play" : "播放", view.Play.Content);
                view.Shutdown();

                var mini = new PeerMiniWindow(() => { })
                {
                    Title = labels.T("PeerTab"), Left = -20000, ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.Manual
                };
                foreach (var resource in window.Resources.MergedDictionaries) mini.Resources.MergedDictionaries.Add(resource);
                mini.Details.Text = view.Summary.Text + "\nUDP RTT  53 ms    ↑ 2/30   ↓ 0/30\nA / B   21 ms / 28 ms";
                mini.Mark.Content = view.Stutter.Content;
                try
                {
                    TestDesktopWindow.Show(mini);
                    UiTransitionWait.Settle(mini);
                    Assert.True(mini.Mark.IsVisible);
                    DesktopFixture.Save(mini, $"peer-mini-{theme}-{english}.png");
                }
                finally { mini.Close(); }
            }, theme);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public async Task 协调节点真实入口验证配对仅摘要降级直连恢复与撤销渲染(ApplicationTheme theme)
    {
        await using var coordinator = await TestCoordinatorServer.StartAsync("ng-peer-coord-ui-", rateLimit: 300, ipRateLimit: 600);
        var directory = coordinator.Directory;
        var adminToken = coordinator.AdminToken;
        var certPin = coordinator.CertPin;
        var serverUrl = coordinator.Url;

        using var admin = new CoordinatorHttpClient(serverUrl, certPin);
        var created = await admin.CreateInvitationAsync(adminToken, 300, CancellationToken.None);

        var directPort = DirectTestPort.Find();

        int? remoteListenPort = null; // 初始阻断直连，先验证「仅摘要」降级
        using var remoteCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var remoteStore = new DeviceStore(Path.Combine(directory.FullName, "remote"));
        var remote = new CoordinatedSession(remoteStore,
            () => new(DateTimeOffset.UtcNow, ExitKind.Wireless, 2, 2, 17, 23, 77, 1800, 4200, 31, 4, AppState.Responsive),
            localAddresses: () => ["127.0.0.1"],
            directListenPort: () => remoteListenPort)
        {
            SyncInterval = TimeSpan.FromMilliseconds(400),
            DirectRetryInterval = TimeSpan.FromMilliseconds(450),
            PairingPollInterval = TimeSpan.FromMilliseconds(250),
            AllowLoopbackDirectEndpoints = true,
            AllowAnyDirectPort = true
        };
        var remoteTask = Task.Run(() => remote.RunAsync(created.Invitation, null, remoteCts.Token));

        try
        {
            DesktopFixture.Run(window =>
            {
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.CoordinatedListenPort = () => remoteListenPort;
                view.CoordinatedSyncInterval = TimeSpan.FromMilliseconds(400);
                view.CoordinatedDirectRetryInterval = TimeSpan.FromMilliseconds(450);
                view.CoordinatedPairingPollInterval = TimeSpan.FromMilliseconds(250);
                view.AllowLoopbackCoordinatedEndpoints = true;
                view.AllowAnyCoordinatedDirectPort = true;
                view.SampleSource = async (publish, token) =>
                {
                    while (true)
                    {
                        await publish(new(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 1, 12, 19, null, 4096, 3072, 28, 3, AppState.Responsive));
                        await Task.Delay(400, token);
                    }
                };
                view.Initialize(Path.Combine(directory.FullName, "local"), null);
                DesktopFixture.ShowPage(window, "PeerToolsTab");
                DesktopFixture.Layout(window, 1180, 760);
                using var frames = new UiTransitionWait.FrameRequests(window);
                try
                {
                    view.Input.Text = created.Invitation;
                    Click(view.Join);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.CheckCode.Text.Length == 6 && remote.Status.Code != null, 7000), view.Notice.Text);
                    Assert.Equal(remote.Status.Code, view.CheckCode.Text);
                    Assert.True(remote.Confirm(view.CheckCode.Text, true));
                    Click(view.Accept);

                    // 1. 直连未开放时，进入「仅摘要」模式且绝不显示直连 RTT
                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Transport.Text.Contains("仅摘要") && view.PeerText.Text.Contains("77%"), 7000), view.Notice.Text);
                    Assert.DoesNotContain("UDP RTT", view.Transport.Text);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"peer-coord-summary-{theme}.png");

                    // 2. 模拟换网/直连恢复：开放新端口后自动重新发现并切换至「已直连」
                    remoteListenPort = directPort;
                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Transport.Text.Contains("已直连") && view.Transport.Text.Contains("UDP RTT"), 8000),
                        $"回环端口 {directPort}，对端阶段 {remote.Status.Phase}，详情 {remote.Status.DirectDetail}，{view.Notice.Text}");
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"peer-coord-direct-{theme}.png");

                    // 3. 断开后检查已信任设备卡片并执行撤销
                    Click(view.Disconnect);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Trusted.Items.Count == 1 && view.Setup.IsVisible, 4000));
                    view.Devices.IsExpanded = true;
                    view.Scroll.ScrollToEnd();
                    UiTransitionWait.Settle(window);
                    Assert.Equal(Visibility.Collapsed, view.Address.Visibility);
                    DesktopFixture.Save(window, $"peer-coord-trust-{theme}.png");

                    Click(view.Forget);
                    // 确认先本地立即删除，不等待网络
                    Assert.Empty(new DeviceStore(Path.Combine(directory.FullName, "local")).List());
                    Assert.Empty(view.Trusted.Items);
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.IsRevoking, 5000));
                }
                finally { view.Shutdown(); }
            }, theme);

            // 等待异步远端撤销完成并核验服务端已撤销
            var waitRevoke = Environment.TickCount64 + 4000;
            while (Environment.TickCount64 < waitRevoke)
            {
                var p = await admin.ListPairsAsync(adminToken, CancellationToken.None);
                if (p.Pairs.All(x => x.Revoked)) break;
                await Task.Delay(100);
            }
            var pairs = await admin.ListPairsAsync(adminToken, CancellationToken.None);
            Assert.All(pairs.Pairs, p => Assert.True(p.Revoked));
        }
        finally
        {
            remoteCts.Cancel();
            try { await remoteTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) when (ex is OperationCanceledException or UnauthorizedAccessException or IOException or SocketException) { }
        }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false, 960)]
    [InlineData(ApplicationTheme.Dark, true, 960)]
    public void 仅摘要与未知状态回放渲染兼容中英文与窄窗布局(ApplicationTheme theme, bool english, int width)
    {
        var directory = Directory.CreateTempSubdirectory("ng-peer-sum-ui-");
        try
        {
            var at = DateTimeOffset.UtcNow;
            var summaryClip = new Clip(at, Marker.Stutter,
            [
                new(new(at.AddSeconds(-1), ExitKind.Ethernet, 1, 2, 13, 19, null, 2048, 1024, 30, 2, AppState.Responsive), null),
                new(new(at, ExitKind.Ethernet, 1, 2, 13, 19, null, 2048, 1024, 30, 2, AppState.Responsive),
                    new(new(at, ExitKind.Wireless, 2, 3, 18, 25, 79, 4096, 2048, 42, 4, AppState.Responsive),
                        null, null, null, false, LinkMode.SummaryOnly))
            ]);
            DesktopFixture.Run(window =>
            {
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, labels);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.Initialize(directory.FullName, null);
                view.SetLanguage(english);
                PanelNavigationPresenter.Show(window, "PeerToolsTab", labels);
                window.MinWidth = width;
                window.MinHeight = 560;
                DesktopFixture.Layout(window, width, 620);
                view.ShowClip(summaryClip);
                UiTransitionWait.Settle(window);
                Assert.Contains(english ? "Summary only" : "仅摘要", view.Transport.Text);
                Assert.DoesNotContain("UDP RTT", view.Transport.Text);
                Assert.True(view.Scroll.ExtentWidth <= view.Scroll.ViewportWidth + 1);
                DesktopFixture.Save(window, $"peer-summary-replay-{theme}-{english}.png");
                view.Seek.Value = 0;
                UiTransitionWait.Settle(window);
                Assert.Contains(english ? "Unknown" : "未知", view.Transport.Text);
                view.Shutdown();
            }, theme);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task 本机撤销优先执行且在节点离线时不崩溃并提示远端未通知()
    {
        await using var coordinator = await TestCoordinatorServer.StartAsync("ng-peer-revoke-ui-");
        var directory = coordinator.Directory;
        var adminToken = coordinator.AdminToken;
        var certPin = coordinator.CertPin;
        var serverUrl = coordinator.Url;

        var localDir = Path.Combine(directory.FullName, "local");
        var remoteDir = Path.Combine(directory.FullName, "remote");
        // 先完成一次真实配对并保存本地信任，随后关闭协调节点模拟节点彻底离线
        using (var admin = new CoordinatorHttpClient(serverUrl, certPin))
        {
            var invite = await admin.CreateInvitationAsync(adminToken, 300, CancellationToken.None);
            var sA = new CoordinatedSession(new DeviceStore(localDir), () => null, localAddresses: () => ["127.0.0.1"], directListenPort: () => null)
            { PairingPollInterval = TimeSpan.FromMilliseconds(200) };
            var sB = new CoordinatedSession(new DeviceStore(remoteDir), () => null, localAddresses: () => ["127.0.0.1"], directListenPort: () => null)
            { PairingPollInterval = TimeSpan.FromMilliseconds(200) };
            using var pairCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var tA = sA.RunAsync(invite.Invitation, null, pairCts.Token);
            var tB = sB.RunAsync(invite.Invitation, null, pairCts.Token);
            while (sA.Status.Code == null || sB.Status.Code == null) await Task.Delay(40, pairCts.Token);
            Assert.True(sA.Confirm(sA.Status.Code!, true));
            Assert.True(sB.Confirm(sB.Status.Code!, true));
            while (new DeviceStore(localDir).List().Length == 0) await Task.Delay(40, pairCts.Token);
            pairCts.Cancel();
            try { await Task.WhenAll(tA, tB); } catch { }
        }
        await coordinator.StopServerAsync();

        // 节点已离线，点击撤销仍须立即删除本机信任且提示未能联系节点
        DesktopFixture.Run(window =>
        {
            var view = (PeerDiagnosticsView)window.FindName("PeerView");
            view.Initialize(localDir, null);
            DesktopFixture.ShowPage(window, "PeerToolsTab");
            DesktopFixture.Layout(window, 1180, 760);
            try
            {
                Assert.Single(view.Trusted.Items);
                Click(view.Forget);
                Assert.Empty(new DeviceStore(localDir).List());
                Assert.Empty(view.Trusted.Items);
                Assert.True(UiTransitionWait.UntilFrame(() => view.Notice.Text.Contains("已撤销本机信任"), 6000), view.Notice.Text);
            }
            finally { view.Shutdown(); }
        }, ApplicationTheme.Dark);
    }

    private sealed class MemoryLogSink : ILogSink
    {
        public List<string> Lines { get; } = [];
        public void Write(string message) { lock (Lines) Lines.Add(message); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false, 1180)]
    [InlineData(ApplicationTheme.Dark, false, 960)]
    [InlineData(ApplicationTheme.Dark, true, 960)]
    public async Task 协调节点超时证书错误与邀请过期在界面显示细分提示并记录脱敏日志(ApplicationTheme theme, bool english, int width)
    {
        await using var coordinator = await TestCoordinatorServer.StartAsync("ng-peer-err-ui-");
        var directory = coordinator.Directory;
        var certPin = coordinator.CertPin;
        var serverUrl = coordinator.Url;

        using var blackhole = new TcpListener(IPAddress.Loopback, 0);
        blackhole.Start();
        var blackholePort = ((IPEndPoint)blackhole.LocalEndpoint).Port;
        using var blackholeCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var blackholeTask = Task.Run(async () =>
        {
            var held = new List<TcpClient>();
            try
            {
                while (!blackholeCts.IsCancellationRequested)
                    held.Add(await blackhole.AcceptTcpClientAsync(blackholeCts.Token));
            }
            catch { }
            finally { foreach (var c in held) c.Dispose(); }
        });

        try
        {
            var secret = new string('A', 64);
            var timeoutInvite = new CoordinatorInvitation($"https://127.0.0.1:{blackholePort}", certPin, Guid.NewGuid(), secret).Format();
            var badPinInvite = new CoordinatorInvitation(serverUrl, new string('0', 64), Guid.NewGuid(), secret).Format();
            var expiredInvite = new CoordinatorInvitation(serverUrl, certPin, Guid.NewGuid(), secret).Format();
            var log = new MemoryLogSink();

            DesktopFixture.Run(window =>
            {
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, labels);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["192.0.2.8"];
                view.CoordinatedRequestTimeout = TimeSpan.FromMilliseconds(260);
                view.CoordinatedPairingRetries = 1;
                view.CoordinatedPairingRetryDelay = TimeSpan.FromMilliseconds(30);
                view.SampleSource = async (publish, token) =>
                {
                    while (true)
                    {
                        await publish(new(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 1, 12, 18, null, 2048, 1024, 24, 2, AppState.Responsive));
                        await Task.Delay(400, token);
                    }
                };
                view.Initialize(Path.Combine(directory.FullName, "local"), null, log);
                view.SetLanguage(english);
                PanelNavigationPresenter.Show(window, "PeerToolsTab", labels);
                window.MinWidth = width;
                window.MinHeight = 560;
                DesktopFixture.Layout(window, width, 680);
                try
                {
                    // 1. 超时细化提示与截图验收
                    view.Input.Text = timeoutInvite;
                    Click(view.Join);
                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Notice.Text.Contains(english ? "timed out" : "超时") && view.Setup.IsVisible, 6000), view.Notice.Text);
                    UiTransitionWait.Settle(window);
                    Assert.True(view.Scroll.ExtentWidth <= view.Scroll.ViewportWidth + 1);
                    DesktopFixture.Save(window, $"peer-coord-timeout-{theme}-{english}.png");

                    // 2. TLS 证书指纹校验失败提示
                    view.Input.Text = badPinInvite;
                    Click(view.Join);
                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Notice.Text.Contains(english ? "TLS verification failed" : "TLS 校验失败") && view.Setup.IsVisible, 5000), view.Notice.Text);

                    // 3. 邀请过期/不存在提示
                    view.Input.Text = expiredInvite;
                    Click(view.Join);
                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Notice.Text.Contains(english ? "expired or not found" : "已过期或不存在") && view.Setup.IsVisible, 5000), view.Notice.Text);
                }
                finally { view.Shutdown(); }
            }, theme);

            Assert.Contains(log.Lines, l => l.Contains("kind=Timeout"));
            Assert.Contains(log.Lines, l => l.Contains("kind=TlsFailure"));
            Assert.Contains(log.Lines, l => l.Contains("kind=InviteExpired"));
            Assert.All(log.Lines, l =>
            {
                Assert.DoesNotContain("127.0.0.1", l);
                Assert.DoesNotContain("NG2/", l);
                Assert.DoesNotContain(secret, l);
                Assert.DoesNotContain(certPin, l);
            });
        }
        finally
        {
            blackholeCts.Cancel();
            blackhole.Stop();
            await blackholeTask;
        }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false, 1180)]
    [InlineData(ApplicationTheme.Dark, false, 1180)]
    [InlineData(ApplicationTheme.Dark, true, 960)]
    public async Task 协调节点等待对端更新与同步延迟在主界面和小窗一致渲染且不污染回放(ApplicationTheme theme, bool english, int width)
    {
        await using var coordinator = await TestCoordinatorServer.StartAsync("ng-peer-wait-ui-", rateLimit: 300, ipRateLimit: 600, leaseSeconds: 20);
        var directory = coordinator.Directory;
        var adminToken = coordinator.AdminToken;
        var certPin = coordinator.CertPin;
        var serverUrl = coordinator.Url;
        var serverPort = new Uri(serverUrl).Port;
        using var admin = new CoordinatorHttpClient(serverUrl, certPin);
        var created = await admin.CreateInvitationAsync(adminToken, 300, CancellationToken.None);
        var parsedInvite = CoordinatorInvitation.Parse(created.Invitation);

        // 用可控回环转发器在 STA 线程外瞬时切断节点通信，避免 Kestrel 优雅关闭阻塞 WPF 测试线程
        using var gateListener = new TcpListener(IPAddress.Loopback, 0);
        gateListener.Start();
        var gatePort = ((IPEndPoint)gateListener.LocalEndpoint).Port;
        var blockGate = 0;
        using var gateLoopCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var activeConnCts = new CancellationTokenSource();
        var gateTask = Task.Run(async () =>
        {
            var workers = new List<Task>();
            try
            {
                while (!gateLoopCts.IsCancellationRequested)
                {
                    var client = await gateListener.AcceptTcpClientAsync(gateLoopCts.Token);
                    if (Volatile.Read(ref blockGate) != 0)
                    {
                        client.Dispose();
                        continue;
                    }
                    workers.Add(Task.Run(async () =>
                    {
                        using (client)
                        using (var upstream = new TcpClient())
                        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(gateLoopCts.Token, activeConnCts.Token))
                        {
                            try
                            {
                                await upstream.ConnectAsync(IPAddress.Loopback, serverPort, linked.Token);
                                var c2u = client.GetStream().CopyToAsync(upstream.GetStream(), linked.Token);
                                var u2c = upstream.GetStream().CopyToAsync(client.GetStream(), linked.Token);
                                await Task.WhenAny(c2u, u2c);
                            }
                            catch { }
                        }
                    }));
                }
            }
            catch { }
            finally { try { await Task.WhenAll(workers); } catch { } }
        });
        var gatedInvitation = new CoordinatorInvitation($"https://127.0.0.1:{gatePort}", certPin, parsedInvite.InviteId, parsedInvite.InviteSecret).Format();

        var sendRemoteSample = true;
        using var remoteCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var remoteStore = new DeviceStore(Path.Combine(directory.FullName, "remote"));
        var remote = new CoordinatedSession(remoteStore,
            () => sendRemoteSample
                ? new(DateTimeOffset.UtcNow, ExitKind.Wireless, 2, 2, -1, -1, 79, 2400, 3600, 62, 4, AppState.Responsive)
                : null,
            localAddresses: () => ["127.0.0.1"],
            directListenPort: () => null)
        {
            SyncInterval = TimeSpan.FromMilliseconds(300),
            PairingPollInterval = TimeSpan.FromMilliseconds(200),
            AllowLoopbackDirectEndpoints = true,
            AllowAnyDirectPort = true
        };
        var remoteTask = Task.Run(() => remote.RunAsync(created.Invitation, null, remoteCts.Token));
        var log = new MemoryLogSink();

        try
        {
            DesktopFixture.Run(window =>
            {
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, labels);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.CoordinatedListenPort = () => null;
                view.CoordinatedSyncInterval = TimeSpan.FromMilliseconds(300);
                view.CoordinatedSyncRequestTimeout = TimeSpan.FromMilliseconds(450);
                view.CoordinatedSummaryFreshnessWindow = TimeSpan.FromMilliseconds(750);
                view.CoordinatedPairingPollInterval = TimeSpan.FromMilliseconds(200);
                view.AllowLoopbackCoordinatedEndpoints = true;
                view.AllowAnyCoordinatedDirectPort = true;
                view.SampleSource = async (publish, token) =>
                {
                    while (true)
                    {
                        await publish(new(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 1, 12, 18, null, 4096, 2048, 27, 2, AppState.Responsive));
                        await Task.Delay(350, token);
                    }
                };
                view.Initialize(Path.Combine(directory.FullName, "local"), null, log);
                view.SetLanguage(english);
                PanelNavigationPresenter.Show(window, "PeerToolsTab", labels);
                window.MinWidth = width;
                window.MinHeight = 560;
                DesktopFixture.Layout(window, width, 720);
                using var frames = new UiTransitionWait.FrameRequests(window);
                try
                {
                    view.Input.Text = gatedInvitation;
                    Click(view.Join);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.CheckCode.Text.Length == 6 && remote.Status.Code != null, 7000), view.Notice.Text);
                    Assert.True(remote.Confirm(view.CheckCode.Text, true));
                    Click(view.Accept);

                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Transport.Text.Contains(english ? "Summary only" : "仅摘要") &&
                        view.PeerText.Text.Contains("79%") &&
                        view.Summary.Text.Contains(english ? "Both public probes unanswered or failed" : "两个公网探针均未应答或失败"), 7000), view.Notice.Text);

                    // 1. 对端停止发新摘要，节点仍在线 -> 显示「等待对端更新」+ 限时过期参考标注，
                    //    同时实时故障判定立即清除旧对端故障，且新录制的滚动帧不再写入旧摘要。
                    sendRemoteSample = false;
                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Transport.Text.Contains(english ? "Waiting for peer" : "等待对端更新") &&
                        view.PeerTitle.Text.Contains(english ? "Stale" : "已过期") &&
                        view.Summary.Text.Contains(english ? "Remote-control cause undetermined" : "当前证据不足以判断远控故障"), 5000),
                        $"Source={view.Source.Text} | Summary={view.Summary.Text} | Transport={view.Transport.Text} | PeerTitle={view.PeerTitle.Text}");
                    Assert.DoesNotContain("UDP RTT", view.Transport.Text);
                    Assert.True(view.Scroll.ExtentWidth <= view.Scroll.ViewportWidth + 1);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"peer-coord-waiting-{theme}-{english}.png");

                    // 泵动 Dispatcher 等待至少 1 个新采样周期后切到滚动回放，确认末尾帧的 Direct 为空（未混入过期样本）
                    var pumpUntil = Environment.TickCount64 + 650;
                    Assert.True(UiTransitionWait.UntilFrame(() => Environment.TickCount64 >= pumpUntil, 2500));
                    Click(view.Rolling);
                    UiTransitionWait.Settle(window);
                    Assert.Contains(english ? "Unknown" : "未知", view.Transport.Text);
                    Assert.Contains(english ? "No samples" : "暂无样本", view.PeerText.Text);
                    Click(view.Live);
                    UiTransitionWait.Settle(window);

                    // 2. 瞬时阻断转发器（租约仍有效） -> 显示「同步延迟」并写入脱敏运行期日志
                    Interlocked.Exchange(ref blockGate, 1);
                    activeConnCts.Cancel();
                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Transport.Text.Contains(english ? "Sync delayed" : "同步延迟") &&
                        view.Source.Text.Contains(english ? "Sync delayed" : "同步延迟"), 6000),
                        $"Source={view.Source.Text} | Transport={view.Transport.Text}");
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"peer-coord-delayed-{theme}-{english}.png");
                }
                finally { view.Shutdown(); }
            }, theme);

            Assert.Contains(log.Lines, l => l.Contains("sync_degraded"));
            Assert.All(log.Lines, l =>
            {
                Assert.DoesNotContain("127.0.0.1", l);
                Assert.DoesNotContain("NG2/", l);
                Assert.DoesNotContain(certPin, l);
            });
        }
        finally
        {
            remoteCts.Cancel();
            gateLoopCts.Cancel();
            activeConnCts.Cancel();
            gateListener.Stop();
            try { await remoteTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) when (ex is OperationCanceledException or UnauthorizedAccessException or IOException or SocketException) { }
            try { await gateTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            activeConnCts.Dispose();
        }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 直连NG1连接拒绝显示细分阶段提示并展开连接详情与记录脱敏日志(ApplicationTheme theme)
    {
        var directory = Directory.CreateTempSubdirectory("ng-peer-ng1-err-");
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var unusedPort = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();

        var log = new MemoryLogSink();
        var secret = new string('C', 64);
        var pin = new string('D', 64);
        var invite = $"NG1/127.0.0.1/{pin}/{secret}";
        try
        {
            DesktopFixture.Run(window =>
            {
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.DirectPort = unusedPort;
                view.LocalAddresses = () => ["192.0.2.8"];
                view.Initialize(directory.FullName, null, log);
                DesktopFixture.ShowPage(window, "PeerToolsTab");
                DesktopFixture.Layout(window, 1180, 760);
                using var frames = new UiTransitionWait.FrameRequests(window);
                try
                {
                    view.Input.Text = invite;
                    Click(view.Join);
                    Assert.True(UiTransitionWait.UntilFrame(() =>
                        view.Notice.Text.Contains("拒绝 TCP 48736") && view.DirectDetailsExpander.IsVisible, 6000), view.Notice.Text);
                    view.DirectDetailsExpander.IsExpanded = true;
                    UiTransitionWait.Settle(window);
                    Assert.Contains("tcp_refused", view.DirectDetailsText.Text);
                    DesktopFixture.Save(window, $"peer-direct-details-{theme}.png");
                }
                finally { view.Shutdown(); }
            }, theme);

            Assert.Contains(log.Lines, l => l.Contains("ng1_failed") && l.Contains("kind=tcp_refused"));
            Assert.All(log.Lines, l =>
            {
                Assert.DoesNotContain("127.0.0.1", l);
                Assert.DoesNotContain("NG1/", l);
                Assert.DoesNotContain(secret, l);
                Assert.DoesNotContain(pin, l);
            });
        }
        finally { directory.Delete(true); }
    }

    private sealed class TestCoordinatorServer : IAsyncDisposable
    {
        private readonly Microsoft.AspNetCore.Builder.WebApplication _server;
        private readonly System.Security.Cryptography.X509Certificates.X509Certificate2 _cert;
        private bool _stopped;

        public DirectoryInfo Directory { get; }
        public string AdminToken { get; }
        public string CertPin { get; }
        public string Url { get; }

        private TestCoordinatorServer(DirectoryInfo directory, Microsoft.AspNetCore.Builder.WebApplication server,
            System.Security.Cryptography.X509Certificates.X509Certificate2 cert, string adminToken, string certPin, string url)
        {
            Directory = directory;
            _server = server;
            _cert = cert;
            AdminToken = adminToken;
            CertPin = certPin;
            Url = url;
        }

        public static async Task<TestCoordinatorServer> StartAsync(string tempPrefix,
            int? rateLimit = null, int? ipRateLimit = null, int? leaseSeconds = null)
        {
            var directory = System.IO.Directory.CreateTempSubdirectory(tempPrefix);
            System.Security.Cryptography.X509Certificates.X509Certificate2? cert = null;
            Microsoft.AspNetCore.Builder.WebApplication? server = null;
            try
            {
                var adminToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                cert = CoordinatorCli.CreateSelfSignedCertificate("127.0.0.1", 7);
                var certPin = cert.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
                var options = new CoordinatorOptions
                {
                    ListenUrl = "https://127.0.0.1:0",
                    PublicUrl = "https://127.0.0.1:0",
                    PinServerCertificate = true,
                    DataDirectory = Path.Combine(directory.FullName, "srv"),
                    AdminTokenHashHex = CoordinatorProtocol.HashSecretHex(adminToken),
                    InMemoryCertificate = cert
                };
                if (rateLimit is { } rl) options.RateLimitPerMinute = rl;
                if (ipRateLimit is { } irl) options.IpRateLimitPerMinute = irl;
                if (leaseSeconds is { } ls) options.LeaseSeconds = ls;
                server = CoordinatorAppBuilder.Build(options);
                await server.StartAsync();
                var url = CoordinatorInvitation.NormalizeServerUrl(
                    server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
                return new TestCoordinatorServer(directory, server, cert, adminToken, certPin, url);
            }
            catch
            {
                if (server is not null)
                {
                    try
                    {
                        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await server.StopAsync(stopCts.Token);
                    }
                    catch { }
                    try { await server.DisposeAsync(); } catch { }
                }
                try { cert?.Dispose(); } catch { }
                try { if (directory.Exists) directory.Delete(true); } catch { }
                throw;
            }
        }

        public async Task StopServerAsync()
        {
            if (_stopped) return;
            _stopped = true;
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _server.StopAsync(stopCts.Token);
            }
            catch { }
            await _server.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await StopServerAsync();
            }
            finally
            {
                try { _cert.Dispose(); } catch { }
                try { if (Directory.Exists) Directory.Delete(true); } catch { }
            }
        }
    }
}
