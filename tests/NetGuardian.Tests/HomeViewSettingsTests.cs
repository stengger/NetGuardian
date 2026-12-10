using System.Text.Json;
using System.Text.RegularExpressions;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Localization;
using Xunit;

namespace NetGuardian.Tests;

public sealed class HomeViewSettingsTests
{
    [Theory]
    [InlineData(null, "standard")]
    [InlineData(" ", "standard")]
    [InlineData("future", "standard")]
    [InlineData("STANDARD", "standard")]
    [InlineData("MiNiMaL", "minimal")]
    public void 首页模式兼容旧设置且仅保留合法规范值(string? value, string expected)
    {
        Assert.Equal("standard", new AppSettings().HomeViewMode);
        Assert.Equal("standard", JsonSerializer.Deserialize<AppSettings>("{}")!.HomeViewMode);
        var settings = new AppSettings { HomeViewMode = value! };
        Assert.Equal(expected, settings.HomeViewMode);
        Assert.Equal(expected, JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!.HomeViewMode);
    }

    [Fact]
    public void 英文资源完整覆盖且所有词条不夹带中文()
    {
        var localizer = new Localizer(); localizer.SetLanguage("en-US");
        Assert.Equal(localizer.KeysForLanguage("zh-CN").Order(), localizer.KeysForLanguage("en-US").Order());
        foreach (var key in localizer.KeysForLanguage("en-US"))
        {
            Assert.False(string.IsNullOrWhiteSpace(localizer.T(key)), key);
            Assert.False(Regex.IsMatch(localizer.T(key), "[\u4e00-\u9fff]"), key + ": " + localizer.T(key));
        }
    }
}
