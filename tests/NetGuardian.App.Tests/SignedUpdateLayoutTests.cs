using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Updates;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Updates;
using NetGuardian.Core.Localization;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class SignedUpdateLayoutTests
{
    [Fact]
    public void 设置只保留检查按钮和简短状态()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "SettingsPanel");
            using var http = new System.Net.Http.HttpClient();
            var version = new Version(1, 2, 0);
            using var session = new UpdateSession(new GitHubUpdateService(http), version);
            var text = new Localizer();
            UpdatePresentation.Apply(window, session, version, text, true);
            var check = (Button)window.FindName("UpdateCheckButton");
            Assert.True(check.IsEnabled);
            Assert.Equal(Visibility.Visible, check.Visibility);
            var status = (TextBlock)window.FindName("UpdateStatusText");
            Assert.Equal(text.T("UpdateIdle"), status.Text);
            Assert.Empty(((Panel)status.Parent).Children.OfType<WrapPanel>().SelectMany(row => row.Children.OfType<ComboBox>()));
        });
    }

    [Theory]
    [InlineData("zh-CN", UpdateError.Network, "UpdateFailed")]
    [InlineData("en-US", UpdateError.Network, "UpdateFailed")]
    [InlineData("zh-CN", UpdateError.Expired, "UpdateExpired")]
    [InlineData("en-US", UpdateError.VerificationFailed, "UpdateVerificationFailed")]
    public void 检查失败只展示对应提示和重试入口(string language, UpdateError error, string message)
    {
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            text.SetLanguage(language);
            var version = new Version(1, 2, 0);
            using var session = new UpdateSession(new FailedCheck(error), version);
            session.CheckAsync().GetAwaiter().GetResult();
            UpdatePresentation.Apply(window, session, version, text, true);
            Assert.Equal(text.T(message), ((TextBlock)window.FindName("UpdateStatusText")).Text);
            var check = (Button)window.FindName("UpdateCheckButton");
            Assert.True(check.IsEnabled);
            Assert.Equal(text.T("UpdateRetry"), check.Content);
            Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("UpdateDownloadButton")).Visibility);
        });
    }

    private sealed class FailedCheck(UpdateError error) : IUpdateService
    {
        public Task<UpdateRelease?> CheckAsync(Version version, CancellationToken token) =>
            Task.FromException<UpdateRelease?>(new UpdateException(error, "主源 HTTP 503，备用源直连超时"));
        public Task<DownloadedUpdate> DownloadAsync(UpdateRelease release, string directory, IProgress<UpdateProgress>? progress,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
