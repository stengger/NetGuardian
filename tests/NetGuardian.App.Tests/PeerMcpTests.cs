using System.IO;
using System.Diagnostics;
using System.Text.Json;
using NetGuardian.App.Mcp;
using NetGuardian.Core.PeerDiagnostics;
using Frame = NetGuardian.Core.PeerDiagnostics.Frame;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerMcpTests
{
    [Fact]
    public void 翻页期间记录过期或查询撤销后不能继续取数()
    {
        var dir = Directory.CreateTempSubdirectory("ng-expired-");
        try
        {
            var time = DateTimeOffset.UtcNow;
            var journal = new DiagnosticJournal(dir.FullName, () => time);
            var session = Guid.NewGuid();
            var pages = new JournalPages();
            var p = TimedProbe.Unknown;
            var rows = Enumerable.Range(1, 64).Select(i => new JournalEntry(session, i,
                new(new(time.AddSeconds(i - 64))), null, p, p, p)).ToArray();
            journal.AppendBatch(rows);
            McpCall Query(int after) => new("read_samples", JsonSerializer.SerializeToElement(new
            {
                id = session.ToString("N"), startSeconds = 0, seconds = 100, afterSequence = after
            }), true);
            var first = pages.Read(Query(0), journal, null, CancellationToken.None);
            var next = JsonSerializer.SerializeToElement(first.Data).GetProperty("nextAfterSequence").GetInt32();
            Assert.Throws<OperationCanceledException>(() => pages.Read(Query(next), journal, null, new CancellationToken(true)));
            time = time.AddHours(1);
            var expired = pages.Read(Query(next), journal, null, CancellationToken.None);
            Assert.True(expired.IsError);
            Assert.Contains("snapshot_expired", JsonSerializer.Serialize(expired.Data));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void 历史会话分页冻结末尾并隔离连接且保持旧八条摘要()
    {
        var dir = Directory.CreateTempSubdirectory("ng-history-mcp-");
        try
        {
            var t = DateTimeOffset.UtcNow.AddMinutes(-5);
            var session = Guid.NewGuid();
            var id = session.ToString("N");
            var history = new DiagnosticJournal(Path.Combine(dir.FullName, "journal"));
            var p = TimedProbe.Unknown;
            var rows = Enumerable.Range(1, 100).Select(i => new JournalEntry(session, i,
                new(new(t.AddSeconds(i - 1), ExitKind.Ethernet, 1, 2, i <= 12 ? -1 : 10, 12,
                        Up: i == 1 ? 13_500_000 : 18_625_000),
                    new(new(t, Cpu: 51), 40, new(0, 30), new(1, 30), false)),
                null, p, p, p, Started: t)).ToArray();
            rows[0] = rows[0] with { AnchorMs=0,PublicA=new(new(0,400),ProbeOutcome.TimedOut,null),
                Frame=rows[0].Frame with { Local=rows[0].Frame.Local with { Exit=ExitKind.Wireless } },
                Wifi=new(410,866.7,520,WirelessBand.Ghz5,44,null), ProbeTraffic=new(new(0,400),5_900_000) };
            foreach (var part in rows.Chunk(50)) history.AppendBatch(part);
            history.AppendBatch([rows[0] with { Session = Guid.NewGuid() }]);
            var segments = new TrafficJournal(Path.Combine(dir.FullName,"traffic"));
            var start = DateTimeOffset.FromUnixTimeSeconds(t.ToUnixTimeSeconds());
            var capture = Guid.NewGuid();
            segments.Append(session, [new(capture,start,TrafficQuality.Measured,
                [new(1,0,2100,25,100,80),new(0,0,0,10,0,10)])
                { Parts = [new(new(TrafficScope.Loopback,Proxy:true),new(1,0,2100,25,0,0)),
                    new(new(TrafficScope.OffLink),new(1,0,0,0,100,80)),new(default,new(0,0,0,10,0,10))] },
                new(capture,start.AddSeconds(1),TrafficQuality.Measured,[])]);
            segments.Append(Guid.NewGuid(),[new(Guid.NewGuid(),start.AddSeconds(2),TrafficQuality.Measured,
                [new(7,0,88223344,0,0,0)])]);
            var old = PeerReport.Analyze(new("analyze_window", JsonSerializer.SerializeToElement(new { }), true),
                rows.Select(r => r.Frame).ToArray());
            var summary = JsonSerializer.SerializeToElement(old.Data).GetProperty("window");
            Assert.Equal(12, summary.GetProperty("candidateCount").GetInt32());
            Assert.Equal(8, summary.GetProperty("latestCandidates").GetArrayLength());
            DesktopFixture.Run(window =>
            {
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.SystemEvents = new((log, from, to) => log == "System" ?
                    [new(t.AddSeconds(31), "Microsoft-Windows-NDIS", 10400)] : []);
                view.Initialize(dir.FullName, null);
                view.LocalAddresses = () => ["127.0.0.1"];
                try
                {
                    DesktopFixture.ShowPage(window, "PeerToolsTab");
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    view.McpRead.IsChecked = true;
                    using var client = new Session();
                    using var other = new Session();
                    Assert.False(view.McpControl.IsEnabled && view.McpControl.IsChecked == true);
                    var listing = JsonSerializer.Deserialize<JsonElement>(client.Call("list_sessions"));
                    Assert.Equal(2, listing.GetProperty("sessions").GetArrayLength());
                    Assert.Contains(id, listing.ToString());
                    var events = client.Call("read_system_events", new { id, startSeconds = 0, seconds = 120 });
                    Assert.Contains("AdapterReset", events);
                    var traffic = JsonSerializer.Deserialize<JsonElement>(
                        client.Call("rank_traffic",new { id, startSeconds = 0, seconds = 60 }));
                    Assert.Equal(2, traffic.GetProperty("coveredSeconds").GetInt32());
                    Assert.Equal(2, traffic.GetProperty("secondsMeasured").GetArrayLength());
                    Assert.Equal(2200, traffic.GetProperty("upload")[0].GetProperty("sent").GetInt64());
                    var detail = traffic.GetProperty("upload")[0].GetProperty("detail");
                    Assert.Equal(2100,detail.GetProperty("proxy")[0].GetInt64());
                    Assert.Equal(100,detail.GetProperty("udp")[0].GetInt64());
                    Assert.Equal(1,traffic.GetProperty("classifiedSeconds").GetInt32());
                    client.Call("rank_traffic",new { id,seconds = 60,atUploadPeak = true },true);
                    Assert.Equal(0, traffic.GetProperty("secondsMeasured")[1].GetProperty("sent").GetInt64());
                    Assert.DoesNotContain("88223344",traffic.ToString());
                    Assert.DoesNotContain("pid",traffic.ToString(),StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("name",traffic.ToString(),StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(dir.FullName,traffic.ToString());
                    Assert.Contains("coveredSeconds",client.Call("rank_traffic", new { seconds = 900 }));
                    client.Call("rank_traffic",new { seconds = 600, startSeconds = 1 },true);
                    client.Call("rank_traffic",new { id, endSecondsAgo = 1, seconds = 600 },true);
                    client.Call("rank_traffic",new { id, seconds = 3601 },true);
                    client.Call("rank_traffic",new { seconds = 604800, endSecondsAgo = 1 },true);
                    client.Call("rank_traffic",new { id, seconds = 60, path="../private" },true);
                    client.Call("rank_traffic",new { seconds = 60, capture = true },true);
                    client.Call("start_traffic",new { seconds = 60 },true);
                    client.Call("stop_traffic",new { },true);
                    var analysis = client.Call("analyze_history", new { id, startSeconds = 0, seconds = 120 });
                    Assert.Contains("Unmatched",analysis);
                    Assert.Equal(2,JsonSerializer.Deserialize<JsonElement>(analysis).GetProperty("ProcessReadings").GetInt32());
                    Assert.Contains("items", client.Call("list_experiments"));
                    client.Call("analyze_history", new { id, startSeconds = 0, seconds = 120, path = "bad" }, true);
                    client.Call("compare_experiments", new { first = id, second = "../private" }, true);
                    client.Call("save_experiment", new { id }, true);
                    Assert.DoesNotContain("NDIS", events);
                    client.Call("read_system_events", new { id, startSeconds = 0, seconds = 120, path = "bad" }, true);
                    client.Call("read_samples", new { id = "../private", startSeconds = 0, seconds = 3600 }, true);
                    client.Call("read_samples", new { id = " " + id, startSeconds = 0, seconds = 3600 }, true);
                    client.Call("read_samples", new { id, startSeconds = int.MaxValue, seconds = 1 }, true);
                    client.Call("read_samples", new { id, startSeconds = 0, seconds = 3601 }, true);
                    client.Call("read_samples", new { id, startSeconds = 0, seconds = 30, path = "bad" }, true);
                    int cursor = 0;
                    var all = new List<int>();
                    do
                    {
                        var page = JsonSerializer.Deserialize<JsonElement>(client.Call("read_samples",
                            new { id, startSeconds = 0, seconds = 3600, afterSequence = cursor }));
                        Assert.DoesNotContain(dir.FullName, page.ToString());
                        Assert.DoesNotContain("127.0.0.1", page.ToString());
                        Assert.Equal(100, page.GetProperty("throughSequence").GetInt32());
                        var data = page.GetProperty("samples");
                        Assert.InRange(data.GetArrayLength(), 1, 60);
                        all.AddRange(data.EnumerateArray().Select(s => s.GetProperty("sequence").GetInt32()));
                        if (cursor == 0)
                        {
                            Assert.Equal(1, all[0]);
                            Assert.Contains("\"upMbps\":108", data[0].ToString());
                            var wireless = data[0].GetProperty("wifi");
                            Assert.Equal(410,wireless.GetProperty("observedMs").GetInt64());
                            Assert.Equal(520,wireless.GetProperty("negotiatedTransmitMbps").GetDouble());
                            Assert.Equal(44,wireless.GetProperty("channel").GetInt32());
                            Assert.False(wireless.GetProperty("cached").GetBoolean());
                            Assert.DoesNotContain("ssid",wireless.ToString(),StringComparison.OrdinalIgnoreCase);
                            var wait = data[0].GetProperty("probeTraffic");
                            Assert.Equal(5_900_000,wait.GetProperty("sentBytes").GetInt64());
                            Assert.Equal(400,wait.GetProperty("endMs").GetInt64());
                            Assert.True(wait.GetProperty("comparable").GetBoolean());
                            var latest = rows[^1] with { Sequence = 101, Frame = new(new(t.AddSeconds(100))) };
                            history.AppendBatch([latest]);
                            var afterSequence = page.GetProperty("nextAfterSequence").GetInt32();
                            other.Call("read_samples", new { id, startSeconds = 0, seconds = 3600, afterSequence }, true);
                            client.Call("read_samples", new { id, startSeconds = 1, seconds = 3599, afterSequence }, true);
                        }
                        cursor = page.GetProperty("nextAfterSequence").ValueKind == JsonValueKind.Null ? 0 :
                            page.GetProperty("nextAfterSequence").GetInt32();
                    } while (cursor > 0 && all.Count <= 100);
                    Assert.Equal(Enumerable.Range(1, 100), all);
                    Assert.False(view.IsSamplingActive);
                }
                finally { view.Shutdown(); }
            });
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void 自动写入失败暂停新捕获且停止时重试()
    {
        var folder = Directory.CreateTempSubdirectory("ng-write-");
        try
        {
            var path = Path.Combine(folder.FullName, "clips");
            File.WriteAllText(path, "模拟目录不可写");
            DesktopFixture.Run(window =>
            {
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.Initialize(folder.FullName, null);
                view.LocalAddresses = () => ["127.0.0.1"];
                var done = new TaskCompletionSource();
                view.SampleSource = async (publish, token) =>
                {
                    var start = DateTimeOffset.UtcNow.AddSeconds(-40);
                    for (int i = 0; i <= 40; i++)
                        await publish(new(start.AddSeconds(i), Cpu: i % 15 == 0 ? 99 : 23));
                    done.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                };
                try
                {
                    DesktopFixture.ShowPage(window, "PeerToolsTab");
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => done.Task.IsCompleted && view.Progress.Text.Contains("写入失败"), 4500));
                    Assert.True(view.IsSamplingActive);
                    Assert.Empty(view.History.Items);
                    File.Delete(path);
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 1, 4000), view.Notice.Text);
                    Assert.Single(view.History.Items);
                    Assert.False(ClipStore.Read(Assert.Single(Directory.GetFiles(path))).Complete);
                }
                finally { view.Shutdown(); }
            });
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void 联动标记的列表与回读保留对端来源且不含路径()
    {
        var folder = Directory.CreateTempSubdirectory("ng-peer-marker-");
        try
        {
            var store = new ClipStore(folder.FullName);
            var at = DateTimeOffset.UtcNow;
            store.Save(new(at, Marker.PeerStutter, [new(new(at, Cpu: 30))]));
            var page = JsonSerializer.SerializeToElement(PeerReport.History(new("list_clips", default, true), store).Data);
            var listed = Assert.Single(page.GetProperty("clips").EnumerateArray());
            var id = listed.GetProperty("id").GetString();
            var read = JsonSerializer.SerializeToElement(PeerReport.History(
                new("read_clip", JsonSerializer.SerializeToElement(new { id }), true), store).Data);
            foreach (var item in new[] { listed, read })
            {
                Assert.Equal("PeerStutter", item.GetProperty("kind").GetString());
                Assert.DoesNotContain(folder.Name, item.ToString());
                Assert.DoesNotContain(".ngclip", item.ToString());
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void 列表可翻页且坏片段不阻断其他记录()
    {
        var folder = Directory.CreateTempSubdirectory("ng-page-");
        try
        {
            var store = new ClipStore(folder.FullName);
            var at = DateTimeOffset.UtcNow;
            for (int i = 0; i < 31; i++)
                store.Save(new(at, Marker.Automatic, [new(new(at, Cpu: 99))]) { Trigger = new(Anomaly.Cpu, 0, 0) });
            File.WriteAllText(store.History()[0].FullName, "bad");
            JsonElement Page(int offset) => JsonSerializer.SerializeToElement(PeerReport.History(
                new("list_clips", JsonSerializer.SerializeToElement(new { offset }), true), store).Data).GetProperty("clips");
            var first = Page(0);
            Assert.Equal(30, first.GetArrayLength());
            Assert.Contains("clip_unavailable", first.ToString());
            var id = Assert.Single(Page(30).EnumerateArray()).GetProperty("id").GetString();
            Assert.False(PeerReport.History(new("read_clip", JsonSerializer.SerializeToElement(new { id }), true), store).IsError);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false)]
    [InlineData(ApplicationTheme.Dark, false)]
    [InlineData(ApplicationTheme.Dark, true)]
    [InlineData(ApplicationTheme.HighContrast, true)]
    public void 离线自动捕获后只读助手可回看同一片段(ApplicationTheme theme, bool english)
    {
        var folder = Directory.CreateTempSubdirectory("ng-auto-");
        try
        {
            DesktopFixture.Run(window =>
            {
                if (theme == ApplicationTheme.HighContrast)
                    window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(theme));
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, labels);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(folder.FullName, null);
                view.SampleSource = async (publish, token) =>
                {
                    var start = DateTimeOffset.UtcNow.AddSeconds(-10);
                    for (int i = -20; i <= 10; i++)
                        await publish(new(start.AddSeconds(i), ExitKind.Wireless, 1, 2, i == 0 ? -1 : 18,
                            i == 0 ? -1 : 30, 85, 500000, 13000000, i == 0 ? 98 : 45, 2));
                    await Task.Delay(Timeout.Infinite, token);
                };
                try
                {
                    view.SetLanguage(english);
                    PanelNavigationPresenter.Show(window, "PeerToolsTab", labels);
                    window.MinWidth = 960;
                    window.MinHeight = 560;
                    DesktopFixture.Layout(window, english ? 960 : 1180, english ? 560 : 760);
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    Assert.True(view.CaptureAnomalies.IsChecked);
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 1, 4500), view.Notice.Text);
                    Assert.False(view.McpRead.IsChecked);
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    view.Open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    UiTransitionWait.Settle(window);
                    Assert.Contains(english ? "Auto capture" : "自动捕获", view.Source.Text);
                    Assert.Contains("CPU", view.Source.Text);
                    Assert.Equal(20, view.Seek.Value);
                    Assert.True(view.Scroll.ExtentWidth <= view.Scroll.ViewportWidth + 1);
                    DesktopFixture.Save(window, $"auto-replay-{theme}-{english}.png");
                    view.History.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"auto-history-{theme}-{english}.png");
                    view.CaptureAnomalies.IsChecked = false;
                    view.McpRead.IsChecked = true;
                    using var client = new Session();
                    Assert.Contains("\"autoCaptureEnabled\":false", client.Call("get_status"));
                    client.Call("list_clips", new { offset = -1 }, true);
                    var clip = JsonSerializer.Deserialize<JsonElement>(client.Call("list_clips")).GetProperty("clips")[0];
                    Assert.Equal("Automatic", clip.GetProperty("kind").GetString());
                    Assert.Contains("HighUpload", clip.GetProperty("trigger").GetProperty("local").GetString());
                    var replay = client.Call("read_clip", new { id = clip.GetProperty("id").GetString() });
                    Assert.Equal(31, JsonSerializer.Deserialize<JsonElement>(replay).GetProperty("samples").GetArrayLength());
                    Assert.DoesNotContain(folder.Name, replay);
                    client.Call("mark_stutter", error: true);
                }
                finally { view.Shutdown(); }
            }, theme == ApplicationTheme.HighContrast ? ApplicationTheme.Dark : theme);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false)]
    [InlineData(ApplicationTheme.Dark, false)]
    [InlineData(ApplicationTheme.Dark, true)]
    [InlineData(ApplicationTheme.HighContrast, true)]
    public void 每次启动默认不允许访问且取消读取会同时撤销控制(ApplicationTheme theme, bool english)
    {
        var folder = Directory.CreateTempSubdirectory("ng-mcp-access-");
        try
        {
            DesktopFixture.Run(window =>
            {
                if (theme == ApplicationTheme.HighContrast)
                    window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(theme));
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, labels);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["192.0.2.3"];
                view.Initialize(folder.FullName, null);
                try
                {
                    view.SetLanguage(english);
                    PanelNavigationPresenter.Show(window, "PeerToolsTab", labels);
                    window.MinWidth = 960;
                    window.MinHeight = 560;
                    DesktopFixture.Layout(window, english ? 960 : 1180, english ? 560 : 760);
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    var read = Assert.IsType<CheckBox>(view.FindName("McpRead"));
                    var control = Assert.IsType<CheckBox>(view.FindName("McpControl"));
                    Assert.Contains(english ? "7 days" : "7 天",view.McpHint.Text);
                    Assert.False(read.IsChecked);
                    Assert.False(control.IsEnabled);
                    read.IsChecked = true;
                    Assert.True(control.IsEnabled);
                    Assert.False(control.IsChecked);
                    control.IsChecked = true;
                    view.Scroll.ScrollToEnd();
                    UiTransitionWait.Settle(window);
                    Assert.True(control.IsVisible && control.ActualHeight > 0);
                    var edge = control.TranslatePoint(new Point(control.ActualWidth,control.ActualHeight), view);
                    Assert.InRange(edge.X, 1, view.ActualWidth);
                    Assert.InRange(edge.Y, 1, view.ActualHeight);
                    DesktopFixture.Save(window, $"mcp-access-{theme}-{english}.png");
                    read.IsChecked = false;
                    Assert.False(control.IsChecked);
                    Assert.False(control.IsEnabled);
                    Assert.False(view.IsSamplingActive);
                }
                finally { view.Shutdown(); }
            }, theme == ApplicationTheme.HighContrast ? ApplicationTheme.Dark : theme);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void 真实标准流校验权限归属标记回放和撤销()
    {
        var folder = Directory.CreateTempSubdirectory("ng-mcp-flow-");
        try
        {
            DesktopFixture.Run(window =>
            {
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.Initialize(folder.FullName, null);
                view.LocalAddresses = () => ["127.0.0.1"];
                view.SampleSource = async (publish, token) =>
                {
                    var at = DateTimeOffset.UtcNow.AddSeconds(-31);
                    for (int i = 0; i <= 31; i++)
                        await publish(new(at.AddSeconds(i), Gateway: 2, PublicA: i == 26 ? -1 : 10, PublicB: 15,
                            Up: i < 20 ? 1000000 : 8000000, Cpu: 52));
                    await Task.Delay(Timeout.Infinite, token);
                };
                DesktopFixture.ShowPage(window, "PeerToolsTab");
                using var frames = new UiTransitionWait.FrameRequests(window);
                try
                {
                    var read = Assert.IsType<CheckBox>(view.FindName("McpRead"));
                    var control = Assert.IsType<CheckBox>(view.FindName("McpControl"));
                    read.IsChecked = true;
                    using var client = new Session();
                    Assert.Contains("control_disabled", client.Call("start_sampling", error: true));
                    Assert.Contains("control_disabled", client.Call("mark_stutter", error: true));
                    Assert.Contains("no_samples", client.Call("analyze_window", error: true));
                    Assert.False(view.IsSamplingActive);
                    control.IsChecked = true;
                    client.VerifyRejectedRequests();
                    client.Call("start_sampling", new { seconds = -1 }, true);
                    client.Call("start_sampling", new { path = "C:/private" }, true);
                    Assert.False(view.IsSamplingActive);
                    client.Call("start_sampling", new { seconds = 90 });
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Stutter.IsEnabled, 3000));
                    Assert.True(view.IsSamplingActive);
                    using var other = new Session();
                    other.Call("stop_sampling", error: true);
                    Assert.True(view.IsSamplingActive);
                    var status = client.Call("get_status");
                    Assert.DoesNotContain(folder.Name, status);
                    Assert.DoesNotContain("127.0.0.1", status);
                    Assert.Contains("publicA", client.Call("analyze_window"));
                    var comparison = JsonSerializer.Deserialize<JsonElement>(client.Call("compare_windows",
                        new { seconds = 10, firstEndSecondsAgo = 20, secondEndSecondsAgo = 0 }));
                    Assert.Equal(8, comparison.GetProperty("first").GetProperty("local").GetProperty("upMbpsMax").GetDouble());
                    Assert.Equal(64, comparison.GetProperty("second").GetProperty("local").GetProperty("upMbpsMax").GetDouble());
                    client.Call("compare_windows", new { seconds = 10, firstEndSecondsAgo = 9, secondEndSecondsAgo = 0 }, true);
                    client.Call("mark_stutter");
                    client.Call("mark_stutter", error: true);
                    client.Call("stop_sampling");
                    Assert.False(view.IsSamplingActive);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 1, 4000), view.Notice.Text);
                    Assert.Single(view.History.Items);
                    var clip = JsonSerializer.Deserialize<JsonElement>(client.Call("list_clips")).GetProperty("clips")[0];
                    var replay = client.Call("read_clip", new { id = clip.GetProperty("id").GetString() });
                    Assert.Contains("AiStutter", replay);
                    Assert.False(JsonSerializer.Deserialize<JsonElement>(replay).GetProperty("complete").GetBoolean());
                    client.Call("read_clip", new { id = "../private" }, true);
                    client.Call("start_sampling", error: true);
                    client.Call("start_sampling", new { replacePrevious = true });
                    control.IsChecked = false;
                    Assert.False(view.IsSamplingActive);
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    control.IsChecked = true;
                    client.Call("stop_sampling", error: true);
                    Assert.True(view.IsSamplingActive);
                    read.IsChecked = false;
                    Assert.True(UiTransitionWait.UntilFrame(() => client.Closed && other.Closed, 3500));
                    Assert.True(view.IsSamplingActive);
                }
                finally { view.Shutdown(); }
            });
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void 仅摘要样本去重且直连滚动缺包不重复累加()
    {
        var now = DateTimeOffset.UtcNow;
        var peer = new Reading(now.AddSeconds(-4), Gateway: -1, PublicA: null, Up: 2_000_000);
        var summary = new Link(peer, null, null, null, false, LinkMode.SummaryOnly);
        var direct = new Link(null, 18, new(2, 30), new(0, 30), true, LinkMode.Direct);
        Frame[] data = [new(new(now.AddSeconds(-5)), summary), new(new(now.AddSeconds(-4)), summary),
            new(new(now.AddSeconds(-1)), direct), new(new(now), direct)];
        var output = PeerReport.Analyze(new("analyze_window", JsonSerializer.SerializeToElement(new { seconds=10 }), true), data);
        var window = JsonSerializer.SerializeToElement(output.Data).GetProperty("window");
        Assert.Equal(2, window.GetProperty("summaryOnlySamples").GetInt32());
        Assert.Equal(2, window.GetProperty("reliableClockSamples").GetInt32());
        Assert.Equal(1, window.GetProperty("peer").GetProperty("samples").GetInt32());
        Assert.Equal(1, window.GetProperty("peer").GetProperty("publicA").GetProperty("unknown").GetInt32());
        Assert.Equal(2, window.GetProperty("worstOutgoingWindow").GetProperty("missing").GetInt32());
        Assert.False(window.GetProperty("coversEdges").GetBoolean());
        Assert.Equal(1, window.GetProperty("local").GetProperty("gaps").GetInt32());
        Assert.Equal(1, window.GetProperty("candidateCount").GetInt32());
    }

    [Fact]
    public void 上传平均值忽略未知流量且双目标无响应和未知分开()
    {
        var now = DateTimeOffset.UtcNow;
        Frame[] data = [new(new(now.AddSeconds(-2), PublicA: -1, PublicB: -1, Up: 16_000_000)),
            new(new(now.AddSeconds(-1), PublicA: -1, Up: 4_000_000)), new(new(now))];
        var result = PeerReport.Analyze(new("analyze_window", JsonSerializer.SerializeToElement(new { seconds=3 }), true), data);
        var local = JsonSerializer.SerializeToElement(result.Data).GetProperty("window").GetProperty("local");
        Assert.Equal(1, local.GetProperty("bothPublicNoReply").GetInt32());
        Assert.Equal(128, local.GetProperty("upMbpsMax").GetDouble());
        Assert.Equal(80, local.GetProperty("upMbpsMean").GetDouble());
        Assert.Equal(2, local.GetProperty("upSamples").GetInt32());
    }

    [Fact]
    public void 历史查询不会清理过期片段或按用户路径打开()
    {
        var folder = Directory.CreateTempSubdirectory("ng-mcp-history-");
        try
        {
            var history = new ClipStore(folder.FullName);
            var now = DateTimeOffset.UtcNow;
            history.Save(new(now, Marker.Stutter, [new(new(now))]));
            var file = Assert.Single(folder.GetFiles());
            file.LastWriteTimeUtc = now.AddDays(-9).UtcDateTime;
            var result = PeerReport.History(new("list_clips", default, true), history);
            Assert.Empty(JsonSerializer.SerializeToElement(result.Data).GetProperty("clips").EnumerateArray());
            Assert.True(File.Exists(file.FullName));
            Assert.True(PeerReport.History(new("read_clip", JsonSerializer.SerializeToElement(new { id=file.FullName }), true), history).IsError);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void 关闭客户端会结束自己的独立采样并保留滚动记录()
    {
        var folder = Directory.CreateTempSubdirectory("ng-mcp-stop-");
        try
        {
            DesktopFixture.Run(window =>
            {
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.Initialize(folder.FullName, null);
                view.SampleSource = async (publish, token) =>
                {
                    await publish(new(DateTimeOffset.UtcNow));
                    await Task.Delay(Timeout.Infinite, token);
                };
                using var frames = new UiTransitionWait.FrameRequests(window);
                try
                {
                    view.McpRead.IsChecked = true;
                    view.McpControl.IsChecked = true;
                    using (var client = new Session())
                    {
                        client.Call("start_sampling");
                        Assert.True(UiTransitionWait.UntilFrame(() => view.Stutter.IsEnabled, 2500));
                    }
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.IsSamplingActive, 3000));
                    Assert.True(view.Rolling.IsEnabled);
                }
                finally { view.Shutdown(); }
            });
        }
        finally { folder.Delete(true); }
    }

    internal sealed class Session : IDisposable
    {
        private readonly Process _process = Process.Start(new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, "NetGuardian.Mcp.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        })!;
        public bool Closed => _process.HasExited;

        public Session()
        {
            try
            {
                var hello = Exchange(new { jsonrpc="2.0", id=0, method="initialize",
                    @params = new { protocolVersion="2025-11-25", capabilities=new {}, clientInfo=new { name="test",version="1" } } });
                Assert.Equal("2025-11-25", hello.GetProperty("result").GetProperty("protocolVersion").GetString());
                _process.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
                var tools = Exchange(new { jsonrpc="2.0", id="list", method="tools/list" })
                    .GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
                var expected = new[] { "get_status", "analyze_window", "compare_windows", "list_clips", "read_clip",
                    "list_sessions", "read_samples", "read_system_events", "analyze_history", "rank_traffic", "list_experiments", "compare_experiments",
                    "start_sampling", "stop_sampling", "mark_stutter" };
                Assert.Equal(expected.Order(), tools.Select(t => t.GetProperty("name").GetString()).Order());
                foreach (var tool in tools)
                {
                    var name = tool.GetProperty("name").GetString();
                    Assert.Equal(name is not ("start_sampling" or "stop_sampling" or "mark_stutter"),
                        tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
                }
            }
            catch { Dispose(); throw; }
        }

        private JsonElement Exchange(object request)
        {
            _process.StandardInput.WriteLine(JsonSerializer.Serialize(request));
            return ReadResponse();
        }

        public void VerifyRejectedRequests()
        {
            _process.StandardInput.WriteLine("{");
            Assert.Equal(-32700, ReadResponse().GetProperty("error").GetProperty("code").GetInt32());
            _process.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"start_sampling","arguments":{"seconds":15,"seconds":20}}}""");
            Assert.Equal(-32602, ReadResponse().GetProperty("error").GetProperty("code").GetInt32());
            _process.StandardInput.WriteLine("""{"jsonrpc":"2.0","method":"tools/call","params":{"name":"start_sampling"}}""");
            Assert.False(JsonSerializer.Deserialize<JsonElement>(Call("get_status")).GetProperty("sampling").GetBoolean());
            Call("switch_wifi", error: true);
            Call("stop_sampling", new { force = true }, true);
        }

        private JsonElement ReadResponse()
        {
            var response = _process.StandardOutput.ReadLineAsync();
            Assert.True(UiTransitionWait.UntilFrame(() => response.IsCompleted, 4000));
            var line = response.GetAwaiter().GetResult();
            Assert.True(line != null, _process.HasExited ? _process.StandardError.ReadToEnd() : "MCP 已断开");
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(line), 1, 48 * 1024);
            return JsonSerializer.Deserialize<JsonElement>(line);
        }

        public string Call(string name, object? arguments = null, bool error = false)
        {
            var result = Exchange(new { jsonrpc="2.0", id=1, method="tools/call", @params=new { name, arguments=arguments ?? new {} } });
            if (result.TryGetProperty("error", out var invalid))
            {
                Assert.True(error && invalid.GetProperty("code").GetInt32() == -32602, result.ToString());
                return invalid.ToString();
            }
            var value = result.GetProperty("result");
            Assert.True(value.GetProperty("isError").GetBoolean() == error, result.ToString());
            return value.GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        public void Dispose()
        {
            if (_process.HasExited) { _process.Dispose(); return; }
            _process.StandardInput.Close();
            if (!_process.WaitForExit(1800)) _process.Kill();
            _process.Dispose();
        }
    }
}
