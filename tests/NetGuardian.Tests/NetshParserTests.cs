using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public class NetshParserTests
{
    [Fact]
    public void 当前网络与扫描保留SSID首尾空格()
    {
        const string ssid = " Office ";
        Assert.Equal(ssid, NetshWifiClient.ParseCurrentSsid($"SSID : {ssid}\nBSSID : aa:bb:cc:dd:ee:ff\n"));
        Assert.Equal(ssid, NetshWifiClient.ParseScanOutput($"SSID 1 : {ssid}\n    Signal : 86%\n").Single().Ssid);
        Assert.Equal(ssid, NetshWifiClient.ParseProfileSsid($"SSID name : \"{ssid}\"\n"));
    }

    [Fact]
    public void 保存配置列表保留首尾空格与仅大小写不同的名称()
    {
        Assert.Equal(new[] { "Office", "office", " Office " }, NetshWifiClient.ParseProfileNames(
            "All User Profile : Office\nAll User Profile : office\nAll User Profile :  Office \n"));
    }

    [Fact]
    public void ParseCurrentSsid_ReturnsSsid()
    {
        const string output = """
            Name                   : Wi-Fi
            State                  : connected
            SSID                   : Office-5G
            BSSID                  : aa:bb:cc:dd:ee:ff
            """;

        Assert.Equal("Office-5G", NetshWifiClient.ParseCurrentSsid(output));
    }

    [Fact]
    public void ParseScanOutput_ParsesNetworks()
    {
        const string output = """
            SSID 1 : Office-5G
                Authentication          : WPA2-Personal
                Encryption              : CCMP
                     Signal             : 86%

            SSID 2 : Guest
                Authentication          : Open
                Encryption              : None
                     Signal             : 42%
            """;

        var networks = NetshWifiClient.ParseScanOutput(output);
        Assert.Equal(2, networks.Count);
        Assert.Equal("Office-5G", networks[0].Ssid);
        Assert.Equal(86, networks[0].SignalPercent);
    }

    public static TheoryData<string, string, bool, bool, bool> InterfaceDiagnosticsCases => new()
    {
        // output, adapterName, adapterUp, hardwareRadioOn, softwareRadioOn
        {
            """
            Name                   : Wi-Fi
            Description            : Intel(R) Wi-Fi
            State                  : connected
            SSID                   : Office-5G
            Radio status           : Hardware On
                                     Software On
            """,
            "Wi-Fi", true, true, true
        },
        {
            """
            名称                   : WLAN
            描述                   : Intel(R) Wi-Fi
            状态                   : 已断开连接
            无线电状态             : 硬件 打开
                                     软件 关闭
            """,
            "WLAN", false, true, false
        }
    };

    [Fact]
    public void 查询失败时忽略残留的禁用或无线电信息()
    {
        var result = NetshWifiClient.ReadDiagnostics((5, "Name : WLAN\nState : disabled\nRadio status : Hardware Off"));
        Assert.Null(result.AdapterEnabled);
        Assert.Null(result.HardwareRadioOn);
        Assert.Contains("退出码 5", result.Detail);
    }

    [Theory]
    [InlineData("disconnected")]
    [InlineData("已断开连接")]
    [InlineData("associating")]
    [InlineData("authenticating")]
    [InlineData("discovering")]
    [InlineData("正在关联")]
    public void 活跃但未连接的接口保持管理启用(string state)
    {
        var result = NetshWifiClient.ParseInterfaceDiagnostics($"Name : WLAN\nState : {state}");
        Assert.True(result.AdapterEnabled);
        Assert.False(result.AdapterUp);
    }

    [Theory]
    [InlineData("")]
    [InlineData("拒绝访问")]
    [InlineData("Name : WLAN\nState : unknown")]
    [InlineData("State : disabled")]
    public void 无法识别的接口信息保留原因且不判禁用(string output)
    {
        var result = NetshWifiClient.ParseInterfaceDiagnostics(output);
        Assert.Null(result.AdapterEnabled);
        Assert.Contains("未知", result.Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 多接口只采用已连接网卡自己的字段(bool connectedFirst)
    {
        const string connected = "名称 : 主网卡\n状态 : 已连接\nSSID : Software Off\n无线电状态 : 硬件 打开\n";
        const string other = "Name : WLAN\nState : disconnected\nRadio status : Hardware Off\n Software Off\n";
        var result = NetshWifiClient.ParseInterfaceDiagnostics(connectedFirst ? connected + other : other + connected);
        Assert.Equal("主网卡", result.AdapterName);
        Assert.True(result.AdapterUp);
        Assert.True(result.HardwareRadioOn);
        Assert.Null(result.SoftwareRadioOn);
    }

    [Theory]
    [MemberData(nameof(InterfaceDiagnosticsCases))]
    public void ParseInterfaceDiagnostics_HandlesEnglishAndChinese(
        string output, string adapterName, bool adapterUp, bool hardwareRadioOn, bool softwareRadioOn)
    {
        var diagnostics = NetshWifiClient.ParseInterfaceDiagnostics(output);
        Assert.Equal(adapterName, diagnostics.AdapterName);
        Assert.True(diagnostics.AdapterPresent);
        Assert.True(diagnostics.AdapterEnabled);
        Assert.Equal(adapterUp, diagnostics.AdapterUp);
        Assert.Equal(hardwareRadioOn, diagnostics.HardwareRadioOn);
        Assert.Equal(softwareRadioOn, diagnostics.SoftwareRadioOn);
    }

    [Fact]
    public void ParseSavedPassword_ReturnsKeyContent()
    {
        const string output = """
            Security settings
            -----------------
                Authentication         : WPA2-Personal
                Cipher                 : CCMP
                Security key           : Present
                Key Content            : secret-12345
            """;

        Assert.Equal("secret-12345", NetshWifiClient.ParseSavedPassword(output));
    }

    [Fact]
    public void ParseProfileNames_ReturnsUserProfiles()
    {
        const string output = """
            Profiles on interface Wi-Fi:

            Group policy profiles (read only)
            ---------------------------------
                <None>

            User profiles
            -------------
                All User Profile     : Office 5G
                All User Profile     : Guest
            """;

        var names = NetshWifiClient.ParseProfileNames(output);
        Assert.Equal(2, names.Count);
        Assert.Equal("Office 5G", names[0]);
    }

    [Fact]
    public void ParseProfileSsid_ReturnsQuotedSsid()
    {
        const string output = """
            Profile Office:
            =======================================================================

            Applied: All User Profile

            Profile information
            -------------------
                Version                : 1
                Type                   : Wireless LAN
                Name                   : Office
                Control options        :
                    Connection mode    : Connect automatically
                    Network broadcast  : Connect only if this network is broadcasting
                    AutoSwitch         : Do not switch to other networks
                    MAC Randomization  : Disabled

            Connectivity settings
            ---------------------
                Number of SSIDs        : 1
                SSID name              : "Office 5G"
            """;

        Assert.Equal("Office 5G", NetshWifiClient.ParseProfileSsid(output));
    }
}

public class WlanProfileXmlTests
{
    [Fact]
    public void BuildWlanProfileXml_EscapesSpecialCharacters()
    {
        var xml = NetshWifiClient.BuildWlanProfileXml("A&B", "pa<ss>", "WPA2-Personal");
        Assert.Contains("A&amp;B", xml);
        Assert.Contains("pa&lt;ss&gt;", xml);
    }

    [Fact]
    public void BuildWlanProfileXml_KeepsSeparateProfileAndSsidNames()
    {
        var xml = NetshWifiClient.BuildWlanProfileXml("NetGuardian-Verify", "Office-5G", "secret", "WPA2-Personal");
        Assert.Contains("<name>NetGuardian-Verify</name>", xml);
        Assert.Contains("<name>Office-5G</name>", xml);
    }
}
