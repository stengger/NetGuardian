using System.Text;
using System.Text.Json;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.SystemCommands;
using Xunit;

namespace NetGuardian.Tests.Optimization;

public sealed class WifiAdapterTuningServiceTests : IDisposable
{
    private const string Adapter = "Wi-Fi [实验] O'Brien";
    private readonly string _directory = Directory.CreateTempSubdirectory("NetGuardian-tuning-").FullName;
    private AdapterTuningBackupStore Store => new(Path.Combine(_directory, "adapter-tuning-backup.json"));

    [Fact]
    public async Task 中英文属性按实际合法选项分类()
    {
        var runner = new DriverRunner();
        var service = CreateService(runner);

        var snapshot = await service.InspectAsync(Adapter);

        Assert.True(snapshot.Succeeded);
        Assert.True(snapshot.IsAdministrator);
        Assert.True(snapshot.HasHealthyWiredFallback);
        Assert.Equal(new[] { WifiAdapterTuningPropertyKind.PreferredBand, WifiAdapterTuningPropertyKind.RoamingAggressiveness,
            WifiAdapterTuningPropertyKind.PowerSaving, WifiAdapterTuningPropertyKind.ChannelWidth,
            WifiAdapterTuningPropertyKind.ThroughputBooster },
            snapshot.Properties.Select(item => item.Kind));
        Assert.Equal(new[] { "2.4 GHz", "5 GHz" }, snapshot.Properties[0].Options.Select(item => item.DisplayValue));
        Assert.Equal(new[] { "1", "2" }, snapshot.Properties[0].Options.Select(item => item.RegistryValue));
        Assert.Contains("O''Brien", Assert.Single(runner.Scripts));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Wi-*")]
    [InlineData("Wi-?")]
    [InlineData("Wi-Fi\n")]
    [InlineData("Wi-Fi\0")]
    public async Task 非法适配器名称不启动命令(string adapterName)
    {
        var runner = new DriverRunner();
        var service = CreateService(runner);

        Assert.False((await service.InspectAsync(adapterName)).Succeeded);
        Assert.False((await service.ApplyPropertyAsync(adapterName, "*PreferredBand", "2")).Succeeded);
        Assert.False((await service.RestorePropertyAsync(adapterName, "*PreferredBand")).Succeeded);
        Assert.False((await service.RestoreAllAsync(adapterName)).Succeeded);
        Assert.Empty(runner.Scripts);
    }

    [Theory]
    [InlineData("*PreferredBand", "999")]
    [InlineData("WakeOnMagicPacket", "2")]
    [InlineData("*", "2")]
    [InlineData("*PreferredBand", "2'; Write-Output 'injected")]
    public async Task 目标必须属于已发现属性的合法选项(string keyword, string target)
    {
        var runner = new DriverRunner();

        Assert.False((await CreateService(runner).ApplyPropertyAsync(Adapter, keyword, target)).Succeeded);
        Assert.Empty(runner.Writes);
        Assert.Empty(Store.Load());
    }

    [Fact]
    public async Task 首次原值可跨服务实例持久保存并单项和批量还原()
    {
        var runner = new DriverRunner();
        var service = CreateService(runner);
        Assert.True((await service.ApplyPropertyAsync(Adapter, "*PreferredBand", "2")).Succeeded);
        Assert.True((await service.ApplyPropertyAsync(Adapter, "roamAggressiveness", "3")).Succeeded);
        Assert.True((await service.ApplyPropertyAsync(Adapter, "*preferredband", "1")).Succeeded);
        Assert.True((await service.ApplyPropertyAsync(Adapter, "*PreferredBand", "2")).Succeeded);
        Assert.True((await service.ApplyPropertyAsync(Adapter, "ChannelWidth", "2")).Succeeded);

        var original = Assert.Single(Store.Load(), item => item.RegistryKeyword == "*PreferredBand");
        Assert.Equal("1", original.OriginalRegistryValue);
        Assert.Equal("2.4 GHz", original.OriginalDisplayValue);
        Assert.Equal("Preferred Band", original.DisplayName);

        var restartedService = CreateService(runner);
        Assert.True((await restartedService.RestorePropertyAsync(Adapter, "*preferredband")).Succeeded);
        Assert.Equal("1", runner.Current["*PreferredBand"]);
        Assert.Equal(2, Store.Load().Count);
        var restored = await restartedService.RestoreAllAsync(Adapter);
        Assert.True(restored.Succeeded);
        Assert.Equal(2, restored.Results.Count);
        Assert.Equal("1", runner.Current["RoamAggressiveness"]);
        Assert.Equal("1", runner.Current["ChannelWidth"]);
        Assert.Empty(Store.Load());
    }

    [Fact]
    public async Task 写入执行前已有原值且还原失败会保留备份()
    {
        var runner = new DriverRunner
        {
            BeforeWrite = () => Assert.Equal("1", Assert.Single(Store.Load()).OriginalRegistryValue)
        };
        var service = CreateService(runner);
        Assert.True((await service.ApplyPropertyAsync(Adapter, "*PreferredBand", "2")).Succeeded);
        runner.FailWrite = true;

        Assert.False((await service.RestorePropertyAsync(Adapter, "*PreferredBand")).Succeeded);
        Assert.Single(Store.Load());
    }

    [Fact]
    public async Task 无法写入备份时中止修改()
    {
        var runner = new DriverRunner();
        Directory.CreateDirectory(Store.Path);

        var result = await CreateService(runner).ApplyPropertyAsync(Adapter, "*PreferredBand", "2");

        Assert.False(result.Succeeded);
        Assert.Contains("备份", result.Message);
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task 备份损坏时中止修改并保留文件()
    {
        var runner = new DriverRunner();
        const string corruptBackup = """[{"adapterName":"Wi-Fi"}]""";
        File.WriteAllText(Store.Path, corruptBackup);

        var result = await CreateService(runner).ApplyPropertyAsync(Adapter, "*PreferredBand", "2");

        Assert.False(result.Succeeded);
        Assert.Empty(runner.Writes);
        Assert.Equal(corruptBackup, File.ReadAllText(Store.Path));
    }

    [Fact]
    public async Task 非管理员可以检查但不能写入或还原()
    {
        var runner = new DriverRunner();
        var service = CreateService(runner, administrator: false);

        Assert.True((await service.ApplyPropertyAsync(Adapter, "*PreferredBand", "2")).RequiresAdministrator);
        Assert.True((await service.RestorePropertyAsync(Adapter, "*PreferredBand")).RequiresAdministrator);
        Assert.True((await service.RestoreAllAsync(Adapter)).RequiresAdministrator);
        Assert.Empty(runner.Scripts);
        Assert.False((await service.InspectAsync(Adapter)).IsAdministrator);
        Assert.Empty(runner.Writes);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private WifiAdapterTuningService CreateService(DriverRunner runner, bool administrator = true) =>
        new(runner, Store, () => administrator, () => true);

    private sealed class DriverRunner : ISystemCommandRunner
    {
        public List<string> Scripts { get; } = [];
        public List<string> Writes { get; } = [];
        public bool FailWrite { get; set; }
        public Action? BeforeWrite { get; init; }
        public Dictionary<string, string> Current { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            ["*PreferredBand"] = "1", ["RoamAggressiveness"] = "1", ["MIMOPowerSaveMode"] = "1",
            ["ChannelWidth"] = "1", ["VendorBoost"] = "1"
        };

        public Task<SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal("powershell.exe", fileName);
            Assert.Equal(new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand" }, arguments.Take(5));
            var script = Encoding.Unicode.GetString(Convert.FromBase64String(arguments[5]));
            Scripts.Add(script);
            if (!script.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal))
            {
                Assert.Contains("Get-NetAdapterAdvancedProperty", script);
                object[] properties =
                [
                    Property("*PreferredBand", "Preferred Band", ["2.4 GHz", "5 GHz"], ["1", "2"]),
                    Property("RoamAggressiveness", "漫游灵敏度", ["最低", "最高"], ["1", "3"]),
                    Property("MIMOPowerSaveMode", "MIMO 节能", ["启用", "禁用"], ["1", "2"]),
                    Property("ChannelWidth", "信道宽度", ["20 MHz", "Auto"], ["1", "2"]),
                    Property("VendorBoost", "吞吐量助推", ["启用", "禁用"], ["1", "2"]),
                    Property("WakeOnMagicPacket", "Wake on Magic Packet", ["On", "Off"], ["1", "2"]),
                    Property("PowerSaveMode", "省电", [], []),
                    Property("UapsdEnabled", "U-APSD", ["On"], ["1", "2"]),
                    Property("*ChannelWidth52", "信道宽度", ["20 MHz", "Auto"], ["1", "1"])
                ];
                return Task.FromResult(new SystemCommandResult(0, JsonSerializer.Serialize(properties)));
            }

            BeforeWrite?.Invoke();
            Writes.Add(script);
            if (FailWrite)
                return Task.FromResult(new SystemCommandResult(1, "模拟拒绝写入"));

            var keyword = Current.Keys.Single(key => script.Contains($"'{key}'", StringComparison.OrdinalIgnoreCase));
            var value = new[] { "1", "2", "3" }.Single(item => script.Contains($"-RegistryValue '{item}'", StringComparison.Ordinal));
            Current[keyword] = value;
            return Task.FromResult(new SystemCommandResult(0, ""));
        }

        private object Property(string keyword, string name, string[] labels, string[] values)
        {
            var selected = Current.GetValueOrDefault(keyword, "1");
            return new
            {
                Name = Adapter, RegistryKeyword = keyword, DisplayName = name,
                DisplayValue = labels.ElementAtOrDefault(Array.IndexOf(values, selected)), RegistryValue = new[] { selected },
                ValidDisplayValues = labels, ValidRegistryValues = values
            };
        }
    }
}
