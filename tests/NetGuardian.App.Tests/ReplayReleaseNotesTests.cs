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

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 恢复安全版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 12, 7), new(1, 12, 8),
            ["共享配置保存", "自动恢复前复核", "恢复结果与告警", "无人值守体检", "整机重启保护"],
            "2026-12-27-release-1.12.8.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 提示布局版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 12, 8), new(1, 12, 9), ["多条提示完整显示"],
            "2026-12-27-release-1.12.9.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 双端诊断助手版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 12, 9), new(1, 13, 0), ["AI 双端诊断", "单独授权操作"],
            "2026-12-28-release-1.13.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 自动捕获版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 13, 0), new(1, 13, 1), ["自动保存异常", "回看触发原因"],
            "2026-12-28-release-1.13.1.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 远控历史版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 13, 1), new(1, 14, 0), ["回看最近一小时", "区分探测与流量", "只读查询"],
            "2026-12-29-release-1.14.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 直连对时版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 14, 0), new(1, 14, 1), ["系统事件", "直连对时", "只读查询", "诊断导航"],
            "2026-12-29-release-1.14.1.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 趋势与反例版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 14, 1), new(1, 15, 0), ["按播放位置补标", "趋势与反例", "协议与应用", "匿名对照"],
            "2026-12-29-release-1.15.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 诊断界面改进版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 15, 0), new(1, 15, 1), ["双端诊断", "读懂结果", "小窗口", "快速测速"],
            "2026-12-29-release-1.15.1.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 快捷标记与应用跟随版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 15, 1), new(1, 16, 0), ["快捷标记", "双端联动", "应用跟随", "保存与隐私"],
            "2026-12-29-release-1.16.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 进程流量与排行版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 16, 0), new(1, 17, 0), ["限时采集", "回看卡顿", "看懂趋势", "本机隐私"],
            "2026-12-29-release-1.17.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 应用性能与计数恢复版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 17, 0), new(1, 17, 1), ["恢复计数", "区分引擎", "看清范围", "旧版回看"],
            "2026-12-29-release-1.17.1.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 上传峰值与分档版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 17, 1), new(1, 18, 0), ["峰值秒排行", "转发与出口", "探测与反例", "数据与兼容"],
            "2026-12-29-release-1.18.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 三机离线回放版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 18, 0), new(1, 19, 0), ["三机对照", "分端查看", "仅相对对照", "本机隐私"],
            "2026-12-29-release-1.19.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 无线回放与实验基准版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 19, 0), new(1, 20, 0), ["无线回放", "画质实验", "基准管理", "数据与兼容"],
            "2026-12-30-release-1.20.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 串流观察和参数试用版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 20, 0), new(1, 21, 0), ["串流手记", "现场对照", "参数试用", "保存与兼容"],
            "2026-12-30-release-1.21.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 首次守护与暂停版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 21, 0), new(1, 21, 1), ["首次开启守护", "切换共享配置", "确认暂停状态", "核对守护状态"],
            "2026-12-31-release-1.21.1.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 诊断证据与采样准备版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 21, 1), new(1, 22, 0), ["综合诊断报告", "网页自动认证", "采样前选应用", "标记和回看"],
            "2027-01-01-release-1.22.0.md", language);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 操作对象和诊断界面版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme, string language)
        => Preview(theme, new(1, 22, 0), new(1, 23, 0), ["告警与凭据", "小窗口与守护", "双端诊断", "诊断与报告"],
            "2027-01-01-release-1.23.0.md", language);

    private static void Preview(ApplicationTheme theme, Version old, Version version, string[] headings, string? fileName = null,
        string? language = null)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var notes = File.ReadAllText(Path.Combine(root, "docs", fileName ?? $"2026-12-23-release-{version}.md"));
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            var suffix = language is null ? theme.ToString() : $"{theme}-{language}";
            if (language is not null)
            {
                text.SetLanguage(language);
                DesktopFixture.SetLabels(window, text);
                ((TextBlock)window.FindName("TrayTitle")).Text = text.T("SettingsStartup");
                ((TextBlock)window.FindName("UserLogonStartupStatusText")).Text = text.T("UserLogonStartupDisabled");
                foreach (var key in new[] { "StartOnUserLogon", "StartMinimizedToTray", "StartMonitoringOnLaunch" })
                    ((ContentControl)window.FindName(key + "CheckBox")).Content = text.T(key);
                var controls = new UpdateSettingsControls(
                    (Wpf.Ui.Controls.ToggleSwitch)window.FindName("AutoDownloadUpdatesCheckBox"),
                    (Wpf.Ui.Controls.ToggleSwitch)window.FindName("ShowReleaseNotesAfterUpdateCheckBox"),
                    (TextBlock)window.FindName("AutoDownloadUpdatesDescription"), new(), _ => throw new InvalidOperationException());
                controls.ApplyLanguage(text);
            }
            PanelNavigationPresenter.Show(window, "SettingsPanel", text);
            using var session = new UpdateSession(new Feed(notes, version), old);
            session.CheckAsync().GetAwaiter().GetResult();
            UpdatePresentation.Apply(window, session, old, text, true);
            var expander = (Expander)window.FindName("UpdateNotesExpander");
            expander.IsExpanded = true;
            DesktopFixture.Layout(window, 1180, 760);
            UiTransitionWait.Settle(window);
            var scroll = (ScrollViewer)window.FindName("SettingsScrollViewer");
            scroll.ScrollToEnd();
            UiTransitionWait.Settle(window);
            var inline = (ReleaseNotesView)window.FindName("UpdateNotesView");
            Check(inline, headings);
            if (language is not null)
            {
                Assert.True(scroll.VerticalOffset >= scroll.ScrollableHeight - 1);
                Assert.True(scroll.ExtentWidth <= scroll.ViewportWidth + 1);
                Assert.InRange(inline.TranslatePoint(new Point(0, inline.ActualHeight), scroll).Y, 1, scroll.ActualHeight + 1);
            }
            DesktopFixture.Save(window, $"update-{version}-{suffix}.png");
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
                var view = Assert.Single(DesktopFixture.Descendants(dialog).OfType<ReleaseNotesView>());
                Check(view, headings);
                DesktopFixture.Save(dialog, $"notes-{version}-{suffix}.png");
                if (language is not null)
                {
                    var reader = DesktopFixture.Descendants(view).OfType<ScrollViewer>().Single();
                    reader.ScrollToEnd();
                    UiTransitionWait.Settle(dialog);
                    Assert.True(reader.VerticalOffset >= reader.ScrollableHeight - 1);
                    DesktopFixture.Save(dialog, $"notes-end-{version}-{suffix}.png");
                }
            }
            finally { dialog.Close(); }
        }, theme);
    }

    private static void Check(ReleaseNotesView view, string[] headings)
    {
        Assert.True(view.IsVisible && view.ActualHeight > 0);
        var content = view.GetPlainText();
        var offset = 0;
        foreach (var heading in headings)
        {
            var index = content.IndexOf(heading, offset, StringComparison.Ordinal);
            Assert.True(index >= offset, $"缺少标题或顺序错误：{heading}");
            offset = index + heading.Length;
        }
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
