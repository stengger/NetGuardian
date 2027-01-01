using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public class DashboardSampleTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-22T10:00:00+08:00");
    private static ConnectivityReport Sample(int minutes, string? network, bool light, bool dnsOk = true) => new()
    {
        CheckedAt = Start.AddMinutes(minutes), NetworkContext = network, IsLightweight = light,
        State = NetworkState.Healthy, Probes = light ? [new("HTTPS test", true, 18)] :
            [new("Gateway ping", true, 2), new("DNS test", dnsOk, dnsOk ? 12 : null), new("HTTPS test", true, 25)]
    };

    [Fact]
    public void 轻量报告保留同网样本和来源且不混入原始探针()
    {
        var selection = new ConnectivityReportSelection();
        var full = Sample(0, "A", false);
        var light = Sample(1, "A", true);
        selection.TryAccept(full, ConnectivityReportOrigin.Manual);
        selection.TryAccept(light, ConnectivityReportOrigin.Background);
        var dns = selection.Measurement("Dns")!;
        Assert.Same(full, dns.Report);
        Assert.Equal(ConnectivityReportOrigin.Manual, dns.Origin);
        Assert.Equal(12d, dns.Timing.AverageMs);
        Assert.Same(light, selection.Measurement("Https")!.Report);
        Assert.Single(selection.Report!.Probes);
        Assert.False(dns.Expired(Start.AddMinutes(4), 90));
        Assert.True(dns.Expired(Start.AddMinutes(6), 90));
    }

    [Theory]
    [InlineData("B")]
    [InlineData(null)]
    public void 切换网络或身份未知时清除此前样本(string? destination)
    {
        var selection = new ConnectivityReportSelection();
        selection.TryAccept(Sample(0, "A", false), ConnectivityReportOrigin.Foreground);
        selection.TryAccept(Sample(1, destination, true), ConnectivityReportOrigin.Background);
        Assert.Null(selection.Measurement("Gateway"));
        Assert.Null(selection.Measurement("Dns"));
    }

    [Fact]
    public void 本次失败覆盖显示且可查上次成功并拒绝更早心跳()
    {
        var selection = new ConnectivityReportSelection();
        selection.TryAccept(Sample(0, "A", false), ConnectivityReportOrigin.Background);
        var fail = Sample(2, "A", false, false);
        selection.TryAccept(fail, ConnectivityReportOrigin.Manual);
        Assert.False(selection.TryAccept(Sample(1, "A", false), ConnectivityReportOrigin.Background));
        Assert.Same(fail, selection.Measurement("Dns")!.Report);
        Assert.Null(selection.Measurement("Dns")!.Timing.AverageMs);
        Assert.Equal(12d, selection.Measurement("Dns")!.LastValidMs);
    }
    [Fact]
    public void 网络变化后迟到的报告不能恢复旧读数()
    {
        var selection = new ConnectivityReportSelection();
        selection.TryAccept(Sample(0, "A", false), ConnectivityReportOrigin.Manual);
        selection.NetworkChanged(Start.AddMinutes(1));
        Assert.False(selection.TryAccept(new() { SampleStartedAt = Start, CheckedAt = Start.AddMinutes(2) }, ConnectivityReportOrigin.Background));
        Assert.Null(selection.Report);
        Assert.Null(selection.Measurement("Dns"));
    }

    [Fact]
    public void 地址通知迟到时只保留变化后测得的样本()
    {
        var selection = new ConnectivityReportSelection();
        selection.TryAccept(Sample(0, "A", false), ConnectivityReportOrigin.Manual);
        var current = Sample(2, "A", true);
        selection.TryAccept(current, ConnectivityReportOrigin.Foreground);
        selection.NetworkChanged(Start.AddMinutes(1));
        selection.NetworkChanged(Start);
        Assert.Same(current, selection.Report);
        Assert.Same(current, selection.Measurement("Https")!.Report);
        Assert.Null(selection.Measurement("Dns"));
    }

    [Theory]
    [InlineData("Gateway")]
    [InlineData("Dns")]
    [InlineData("Https")]
    [InlineData(null)]
    public void 无延迟样本时定位本次断网故障(string? group)
    {
        var selection = new ConnectivityReportSelection();
        Assert.Null(selection.Diagnostics(group));
        var report = new ConnectivityReport { State = NetworkState.WifiDisconnected,
            Probes = [new("Adapter", true), new("Wi-Fi connection", false)] };
        selection.TryAccept(report, ConnectivityReportOrigin.Background);
        var target = selection.Diagnostics(group)!.Value;
        Assert.Same(report, target.Report);
        Assert.Equal(ConnectivityReportOrigin.Background, target.Origin);
        Assert.Equal(1, target.Index);
    }

    [Fact]
    public void 历史卡片保留来源而检测明细始终指向本次报告()
    {
        var selection = new ConnectivityReportSelection();
        var full = Sample(0, "A", false, false);
        var light = Sample(1, "A", true);
        selection.TryAccept(full, ConnectivityReportOrigin.Manual);
        selection.TryAccept(light, ConnectivityReportOrigin.Background);
        Assert.Equal((full, ConnectivityReportOrigin.Manual, 1), selection.Diagnostics("Dns")!.Value);
        Assert.Same(light, selection.Diagnostics(null)!.Value.Report);
    }

    [Fact]
    public void 仅本轮有效的慢响应提示延迟偏高且保留连通状态()
    {
        DesktopFixture.Run(window =>
        {
            var selection = new ConnectivityReportSelection();
            selection.TryAccept(new() { CheckedAt = Start, NetworkContext = "A", State = NetworkState.Healthy,
                Probes = [new("HTTPS test", true, 736)] }, ConnectivityReportOrigin.Background);
            var sample = selection.Measurement("Https");
            bool Render(MeasurementFreshness freshness) => DashboardPresentation.RenderMeasurement(
                (System.Windows.Controls.TextBlock)window.FindName("HomeHttpsValue"),
                (System.Windows.Controls.TextBlock)window.FindName("HomeHttpsSamples"), sample, "Https", new(), freshness, Start.AddMinutes(5));
            Assert.True(Render(MeasurementFreshness.Current));
            Assert.False(Render(MeasurementFreshness.Skipped));
            Assert.False(Render(MeasurementFreshness.Expired));
            Assert.Equal(NetworkState.Healthy, selection.Report!.State);
        });
    }

    [Theory]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Light)]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Dark)]
    public void 诊断卡片呈现实测时间跳过过期和失败(Wpf.Ui.Appearance.ApplicationTheme theme)
    {
        DesktopFixture.Run(window =>
        {
            var value = (System.Windows.Controls.TextBlock)window.FindName("HomeDnsValue");
            var caption = (System.Windows.Controls.TextBlock)window.FindName("HomeDnsSamples");
            var selection = new ConnectivityReportSelection();
            var text = new NetGuardian.Core.Localization.Localizer();
            void Render(int minute)
            {
                var sample = selection.Measurement("Dns");
                var freshness = selection.Freshness(sample, Start.AddMinutes(minute), 90);
                DashboardPresentation.RenderMeasurement(value, caption, sample, "Dns", text, freshness, Start.AddMinutes(minute));
                HomeViewPresentation.RenderRing(window, "Dns", sample?.Timing, false, freshness);
            }
            var arc = (System.Windows.Shapes.Path)window.FindName("MinimalDnsArc");
            Render(0);
            Assert.Contains("等待", caption.Text);
            Assert.Same(window.FindResource("CardStrokeColorDefaultBrush"), arc.Stroke);
            selection.TryAccept(Sample(0, "A", false), ConnectivityReportOrigin.Manual);
            Render(0);
            Assert.Same(window.FindResource("StatusHealthyBrush"), arc.Stroke);
            Assert.StartsWith("本轮", caption.Text);
            DesktopFixture.ShowPage(window, "StatusPanel");
            DesktopFixture.Layout(window, 1040, 660);
            DesktopFixture.Save(window, $"metric-now-{theme}.png");
            selection.TryAccept(Sample(1, "A", true), ConnectivityReportOrigin.Foreground);
            Render(1);
            Assert.Contains("12 ms", value.Text);
            Assert.Contains("跳过", caption.Text);
            Assert.Same(window.FindResource("TextFillColorSecondaryBrush"), value.Foreground);
            DesktopFixture.Layout(window, 1040, 660);
            DesktopFixture.Save(window, $"metric-skipped-{theme}.png");
            Assert.Same(window.FindResource("StatusWarningBrush"), arc.Stroke);
            Render(5);
            Assert.Contains("过期", caption.Text);
            Assert.Contains("5 分钟前", caption.Text);
            Assert.Contains(Start.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), Assert.IsType<string>(value.ToolTip));
            Assert.Same(window.FindResource("TextFillColorSecondaryBrush"), value.Foreground);
            Assert.Same(window.FindResource("CardStrokeColorDefaultBrush"), arc.Stroke);
            selection.TryAccept(Sample(32, "A", false, false), ConnectivityReportOrigin.Foreground);
            Render(32);
            Assert.Same(window.FindResource("StatusDangerBrush"), arc.Stroke);
            Assert.Contains("失败", value.Text);
            Assert.Contains("12 ms", caption.Text);
        }, theme);
    }
}
