using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Updates;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Updates;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class ReplayReleaseNotesTests
{
    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 回放版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 8, 13), new(1, 9, 0), ["故障回放", "恢复演练", "证据与建议"]);

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 双端诊断说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 9, 0), new(1, 10, 0), ["双端诊断", "刚才卡了", "判断边界"]);

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 协调节点版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 10, 0), new(1, 11, 0), ["自建协调节点", "自动重连与加密降级", "零节点保留与部署工具"]);

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 协调节点容错优化版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 11, 0), new(1, 11, 1), ["协调节点跨网超时与瞬时重试", "细分故障提示与脱敏诊断日志", "配对到期判定修正"], "2026-12-24-release-1.11.1.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 协调节点持续同步稳定性版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 11, 1), new(1, 11, 2), ["协调节点持续同步稳定性优化", "清晰区分等待对端、同步延迟与授权过期", "同步健壮性修正与运行期脱敏日志"], "2026-12-24-release-1.11.2.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void IP信息分层局域网直连诊断与自动加载版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 11, 2), new(1, 12, 0), ["IP 信息页分层重构", "同局域网直连地址自动刷新与阶段诊断", "只读子页统一安全自动加载"], "2026-12-24-release-1.12.0.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void WiFi缓存与多目标自动加载版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 12, 0), new(1, 12, 1), ["Wi-Fi 页自动展示系统缓存附近网络", "多目标诊断页轻量自动检测与就地开关"], "2026-12-25-release-1.12.1.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 明确设备故障快速升级版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 12, 1), new(1, 12, 2), ["明确无线设备故障（如代码 10）快速升级恢复", "恢复等待状态与诊断包证据增强"], "2026-12-25-release-1.12.2.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void WiFi自动扫描与直接连接版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 12, 2), new(1, 12, 3), ["Wi-Fi 页进页先出缓存并自动实时扫描", "支持无密码热点一键直连与加密热点弹窗直连"], "2026-12-25-release-1.12.3.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void WiFi直连安全加固与扫描状态机修复版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 12, 3), new(1, 12, 4), ["加固 Wi-Fi 页「连接」直连事务与配置保护", "统一 Wi-Fi 认证协议支持与密码校验", "修复实时扫描来源判定与缓存换网状态机"], "2026-12-25-release-1.12.4.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void WiFi主栏精简与凭据验证事务统一版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 12, 4), new(1, 12, 5), ["Wi-Fi 工具栏更简洁", "验证备用网络后尝试切回原网络", "保留已有网络设置", "双端诊断减少重复直连"], "2026-12-25-release-1.12.5.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 守护任务安全加固与全项目精简版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 12, 5), new(1, 12, 6), ["后台计划任务归属校验更严格", "开机守护状态显示更准确", "日志读取与超长记录容错增强", "界面与底层代码精简"], "2026-12-26-release-1.12.6.md");

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 备用网络验证版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
        => Preview(theme, new(1, 12, 6), new(1, 12, 7), ["连接与添加备用网络", "设置密码与改名", "取消与恢复", "联网与保存结果"], "2026-12-26-release-1.12.7.md");

    private static void Preview(ApplicationTheme theme, Version old, Version version, string[] headings, string? fileName = null)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var notes = File.ReadAllText(Path.Combine(root, "docs", fileName ?? $"2026-12-23-release-{version}.md"));
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            DesktopFixture.ShowPage(window, "SettingsPanel");
            using var session = new UpdateSession(new Feed(notes, version), old);
            session.CheckAsync().GetAwaiter().GetResult();
            UpdatePresentation.Apply(window, session, old, text, true);
            var expander = (Expander)window.FindName("UpdateNotesExpander");
            expander.IsExpanded = true;
            DesktopFixture.Layout(window, 1180, 760);
            UiTransitionWait.Settle(window);
            ((ScrollViewer)window.FindName("SettingsScrollViewer")).ScrollToEnd();
            UiTransitionWait.Settle(window);
            Check((ReleaseNotesView)window.FindName("UpdateNotesView"), headings);
            DesktopFixture.Save(window, $"update-{version}-{theme}.png");
            var dialog = new ReleaseNotesDialog(text, version, notes)
            {
                Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, ShowActivated = false
            };
            foreach (var resources in window.Resources.MergedDictionaries)
                dialog.Resources.MergedDictionaries.Add(resources);
            try
            {
                TestDesktopWindow.Show(dialog);
                UiTransitionWait.Settle(dialog);
                Check(Assert.Single(DesktopFixture.Descendants(dialog).OfType<ReleaseNotesView>()), headings);
                DesktopFixture.Save(dialog, $"notes-{version}-{theme}.png");
            }
            finally { dialog.Close(); }
        }, theme);
    }

    private static void Check(ReleaseNotesView view, string[] headings)
    {
        Assert.True(view.IsVisible && view.ActualHeight > 0);
        var content = view.GetPlainText();
        foreach (var heading in headings) Assert.Contains(heading, content);
        Assert.DoesNotContain("**", content);
    }

    private sealed class Feed(string notes, Version target) : IUpdateService
    {
        public Task<UpdateRelease?> CheckAsync(Version version, CancellationToken token) => Task.FromResult<UpdateRelease?>(new(
            target, notes, new Uri($"https://github.com/stengger/NetGuardian/releases/tag/v{target}"),
            new UpdateAsset("setup.exe", new Uri("https://github.com"), 100, null),
            new UpdateAsset("setup.exe.sha256", new Uri("https://github.com"), 100, null)));
        public Task<DownloadedUpdate> DownloadAsync(UpdateRelease release, string directory, IProgress<UpdateProgress>? progress, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
