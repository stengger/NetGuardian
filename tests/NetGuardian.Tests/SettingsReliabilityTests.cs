using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class SettingsReliabilityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NetGuardian-settings-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void 旧配置默认开启更新偏好且没有历史记录()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "settings.json");
        File.WriteAllText(path, """{"language":"en-US","startMinimizedToTray":true}""");

        var store = new SettingsStore(path);
        Assert.True(store.TryLoad(out var settings));
        Assert.Equal("en-US", settings.Language);
        Assert.True(settings.AutoDownloadUpdates);
        Assert.True(settings.ShowReleaseNotesAfterUpdate);
        Assert.Null(settings.LastSeenReleaseNotesVersion);
        Assert.Null(settings.LastAutoUpdateCheckUtc);
    }

    [Theory]
    [InlineData("{\"policy\":null}")]
    [InlineData("{\"profiles\":null}")]
    [InlineData("{\"profiles\":[null]}")]
    [InlineData("null")]
    public void 结构损坏的配置回退最近有效备份(string invalidJson)
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new SettingsStore(path);
        store.Save(new AppSettings { Profiles = [new WifiProfile { Ssid = "备用网络" }] });
        store.Save(new AppSettings { Profiles = [new WifiProfile { Ssid = "新网络" }] });
        File.WriteAllText(path, invalidJson);
        Assert.Equal("备用网络", store.Load().Profiles.Single().Ssid);
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
