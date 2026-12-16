using System.Text.Json;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class PrivacyCoverageTests
{
    private const string Stamp = "2026-12-12 12:12:12 +08:00  ";
    private const string GuidText = "fa152af3-7068-4d93-b423-2a11e06de199";

    [Theory]
    [InlineData("RecoverySwitchWifi：Old Home 5G", "Old Home 5G")]
    [InlineData("RecoverySwitchWifi：12", "12")]
    [InlineData("[Info/Recovery] 恢复策略：尝试切换到优先级 Wi-Fi：Old Home 5G。", "Old Home 5G")]
    [InlineData("[Info/Recovery] Recovery policy: trying priority Wi-Fi: Old Home 5G.", "Old Home 5G")]
    [InlineData("[Warning/Wifi] Guest North 密码验证失败，未加入恢复优先级列表。", "Guest North")]
    [InlineData("[Info/System] 12 密码验证失败，未加入恢复优先级列表。", "12")]
    [InlineData("[Info/System] Guest North password verification failed. It was not added to recovery priority.", "Guest North")]
    [InlineData("SSID=Guest North BSSID=aa-bb-cc-dd-ee-ff", "Guest North")]
    [InlineData("RecoverySwitchWifi：Guest 2.4G", "Guest 2.4G")]
    [InlineData("候选：Guest North(优先级 3，信号 80%) 未试", "Guest North")]
    [InlineData("RecoverySwitchWifi：Guest 5G | 下一项", "Guest 5G")]
    [InlineData("已通过 Guest North 验证公网连接。", "Guest North")]
    [InlineData("Internet access verified through Guest North.", "Guest North")]
    public void 未保存网络从后续日志识别并在较早文件使用同一代号(string message, string name)
    {
        var redactor = new DiagnosticBundleRedactor(new(), DiagnosticExportMode.Privacy);
        var log = Stamp + message + "\r\nv1.7.12 12 ms 12%";
        redactor.Discover("app.log", log);
        using var status = JsonDocument.Parse(redactor.Redact("status.json", JsonSerializer.Serialize(new { Detail = name })));
        var alias = status.RootElement.GetProperty("Detail").GetString();
        Assert.Matches(@"^WiFi-\d+$", alias);
        Assert.Equal(Stamp + message.Replace(name, alias).Replace("aa-bb-cc-dd-ee-ff", "MAC-01") +
            "\r\nv1.7.12 12 ms 12%", redactor.Redact("app.log", log));
    }

    [Fact]
    public void 与日期版本和时间同名的网络仅在明确位置替换()
    {
        var redactor = new DiagnosticBundleRedactor(new(), DiagnosticExportMode.Privacy);
        const string log = Stamp + "SSID=2026-12-12 | SSID=12:12:12 | SSID=1.7.12 | 版本 1.7.12";
        Assert.Equal(Stamp + "SSID=WiFi-01 | SSID=WiFi-02 | SSID=WiFi-03 | 版本 1.7.12", redactor.Redact("app.log", log));
    }

    [Fact]
    public void 动作目标与候选详情保留优先级信号和时间()
    {
        const string details = "Old House(优先级 12，信号 87%) 失败；12(优先级 2，信号 12%) 已跳过";
        var row = JsonSerializer.Serialize(new { incident = new { Kind = "ActionResult", Target = "New House",
            Detail = "剩余 12 ms。" + details, WifiSwitch = new { Details = details } } });
        var redactor = new DiagnosticBundleRedactor(new(), DiagnosticExportMode.Privacy);
        redactor.Discover("events.jsonl", row);
        using var doc = JsonDocument.Parse(redactor.Redact("events.jsonl", row));
        var step = doc.RootElement.GetProperty("incident");
        var names = redactor.Redact("app.log", "New House|Old House|SSID=12").Replace("SSID=", "").Split('|');
        Assert.All(names, name => Assert.Matches(@"^WiFi-\d+$", name));
        Assert.Equal(3, names.Distinct().Count());
        Assert.Equal(names[0], step.GetProperty("Target").GetString());
        var expected = $"{names[1]}(优先级 12，信号 87%) 失败；{names[2]}(优先级 2，信号 12%) 已跳过";
        Assert.Equal(expected, step.GetProperty("WifiSwitch").GetProperty("Details").GetString());
        Assert.Equal("剩余 12 ms。" + expected, step.GetProperty("Detail").GetString());
        Assert.Equal(Stamp + expected, redactor.Redact("app.log", Stamp + details));
        Assert.Contains("DNS", redactor.Redact("events.jsonl", """{"Kind":"ActionResult","Target":"DNS"}"""));
    }

    [Theory]
    [InlineData(DiagnosticExportMode.Privacy)]
    [InlineData(DiagnosticExportMode.Detailed)]
    public void 门户接口个人目录与代理快照按导出模式处理(DiagnosticExportMode mode)
    {
        const string domain = "portal.campus.invalid";
        const string origin = "https://" + domain + ":8443";
        const string path = @"C:\Users\Fake User\AppData\Local";
        var settings = new AppSettings { Profiles = [new WifiProfile { Ssid = "Guest North",
            PortalAuth = new PortalAuthConfig { AllowedOrigin = origin } }] };
        var redactor = new DiagnosticBundleRedactor(settings, mode);
        var config = redactor.Redact("settings.json", JsonSerializer.Serialize(new { allowedOrigin = origin }));
        var proxy = redactor.Redact("proxy.json",
            """{"ActiveVpnInterfaces":[{"Name":"Private Office","Description":"Private Tunnel Driver","InterfaceType":"Tunnel"}]}""");
        var status = redactor.Redact("status.json", JsonSerializer.Serialize(new { InterfaceId = "{" + GuidText + "}", Path = path }));
        using var parsed = JsonDocument.Parse(status);
        var log = redactor.Redact("app.log", $"{path} {GuidText.ToUpperInvariant()} {domain} Private Office Private Tunnel Driver Guest North password=FAKE_SECRET");
        Assert.DoesNotContain("FAKE_SECRET", log);
        Assert.Contains("Tunnel\"", proxy);
        if (mode == DiagnosticExportMode.Detailed)
        {
            Assert.Contains(origin, config);
            Assert.Contains("Private Office", proxy);
            Assert.Contains("Private Tunnel Driver", proxy);
            Assert.Contains("Guest North", log);
            Assert.Contains(GuidText, status);
            Assert.Contains(path, log);
            return;
        }
        foreach (var raw in new[] { domain, "Private Office", "Private Tunnel Driver", "Fake User", GuidText, "Guest North" })
            Assert.DoesNotContain(raw, config + proxy + status + log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("https://Host-01:8443", config);
        Assert.Contains("Host-01", log);
        Assert.Contains(parsed.RootElement.GetProperty("InterfaceId").GetString()!.Trim('{', '}'), log);
        Assert.Contains(parsed.RootElement.GetProperty("Path").GetString()!, log);
        using var vpn = JsonDocument.Parse(proxy);
        foreach (var key in new[] { "Name", "Description" })
            Assert.Contains(vpn.RootElement.GetProperty("ActiveVpnInterfaces")[0].GetProperty(key).GetString()!, log);
    }
}
