using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetGuardian.Core.SystemCommands;

namespace NetGuardian.Core.Optimization;

public enum WifiAdapterTuningPropertyKind { PreferredBand, RoamingAggressiveness, PowerSaving, ChannelWidth, ThroughputBooster }

public sealed record AdapterTuningOption(string DisplayValue, string RegistryValue);

public sealed record WifiAdapterTuningProperty(WifiAdapterTuningPropertyKind Kind, string RegistryKeyword, string DisplayName,
    string? DisplayValue, string? RegistryValue, IReadOnlyList<AdapterTuningOption> Options);

public sealed record WifiAdapterTuningSnapshot(string AdapterName, bool Succeeded, bool IsAdministrator,
    bool HasHealthyWiredFallback, IReadOnlyList<WifiAdapterTuningProperty> Properties,
    IReadOnlyList<AdapterTuningBackupEntry> Backups, string? Error = null);

public sealed record AdapterTuningChangeResult(string RegistryKeyword, bool Succeeded, string Message, bool RequiresAdministrator = false);

public sealed record AdapterTuningBatchRestoreResult(bool Succeeded, string Message, IReadOnlyList<AdapterTuningChangeResult> Results,
    bool RequiresAdministrator = false);

public interface IWifiAdapterTuningService
{
    Task<WifiAdapterTuningSnapshot> InspectAsync(string adapterName, CancellationToken cancellationToken = default);
    Task<AdapterTuningChangeResult> ApplyPropertyAsync(string adapterName, string registryKeyword, string targetRegistryValue,
        CancellationToken cancellationToken = default);
    Task<AdapterTuningChangeResult> RestorePropertyAsync(string adapterName, string registryKeyword,
        CancellationToken cancellationToken = default);
    Task<AdapterTuningBatchRestoreResult> RestoreAllAsync(string adapterName, CancellationToken cancellationToken = default);
}

public sealed class WifiAdapterTuningService : IWifiAdapterTuningService
{
    private const string InvalidAdapterMessage = "无线网卡名称无效。";
    private const string AdministratorMessage = "请以管理员身份运行后再修改或还原网卡高级属性。";
    private const string BackupReadError = "无法读取网卡调优备份。";
    private static readonly Regex RegistryKeywordPattern = new(@"\A\*?[a-z0-9_.-]+\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly string[] VirtualAdapterMarkers =
        ["virtual", "loopback", "tunnel", "hyper-v", "vmware", "virtualbox", "wintun", "tap-windows", "vpn", "虚拟", "环回", "隧道"];
    private static readonly (WifiAdapterTuningPropertyKind Kind, string[] Keywords, string[] DisplayNames)[] PropertyKinds =
    [
        (WifiAdapterTuningPropertyKind.PreferredBand, ["PreferredBand", "PreferBand", "BandPreference"],
            ["Preferred Band", "Band Preference", "首选频段", "偏好频段"]),
        (WifiAdapterTuningPropertyKind.RoamingAggressiveness, ["RoamAggressiveness", "RoamingAggressiveness", "RoamingSensitivityLevel", "RoamingSensitivity", "RoamingLevel"],
            ["Roaming Aggressiveness", "Roaming Sensitivity", "漫游主动性", "漫游灵敏度", "漫游敏感度"]),
        (WifiAdapterTuningPropertyKind.PowerSaving, ["MIMOPowerSaveMode", "UapsdEnabled", "PowerSaveMode", "WirelessModePowerSave", "PowerSavingMode", "WmmPowerSave"],
            ["Power Saving", "Power Save", "Power Management", "U-APSD", "节能", "省电"]),
        (WifiAdapterTuningPropertyKind.ChannelWidth, ["ChannelWidth24", "ChannelWidth52", "ChannelWidth5", "ChannelWidth", "ChannelBandwidth", "BandwidthCapability"],
            ["Channel Width", "Channel Bandwidth", "信道宽度", "信道带宽"]),
        (WifiAdapterTuningPropertyKind.ThroughputBooster, ["ThroughputBoosterEnabled", "ThroughputBooster", "TxBurst"],
            ["Throughput Booster", "吞吐量助推", "吞吐量增强", "吞吐量提升"])
    ];

    private readonly ISystemCommandRunner _runner;
    private readonly AdapterTuningBackupStore _backupStore;
    private readonly Func<bool> _isAdministrator;
    private readonly Func<bool> _hasHealthyWiredFallback;

    public WifiAdapterTuningService(AdapterTuningBackupStore backupStore)
        : this(new ProcessCommandRunner(outputEncoding: Encoding.UTF8), backupStore)
    {
    }

    public WifiAdapterTuningService(ISystemCommandRunner runner, AdapterTuningBackupStore backupStore,
        Func<bool>? isAdministrator = null, Func<bool>? hasHealthyWiredFallback = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _backupStore = backupStore ?? throw new ArgumentNullException(nameof(backupStore));
        _isAdministrator = isAdministrator ?? IsCurrentUserAdministrator;
        _hasHealthyWiredFallback = hasHealthyWiredFallback ?? CheckHealthyWiredFallback;
    }

    public async Task<WifiAdapterTuningSnapshot> InspectAsync(string adapterName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidAdapterName(adapterName))
            return new(adapterName, false, false, false, [], [], InvalidAdapterMessage);

        var (properties, error) = await QueryPropertiesAsync(adapterName, cancellationToken).ConfigureAwait(false);
        var backups = LoadBackups(adapterName, out var backupError);
        return new(adapterName, error is null, _isAdministrator(), _hasHealthyWiredFallback(), properties, backups, error ?? backupError);
    }

    public async Task<AdapterTuningChangeResult> ApplyPropertyAsync(string adapterName, string registryKeyword,
        string targetRegistryValue, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidAdapterName(adapterName)) return new(registryKeyword, false, InvalidAdapterMessage);
        if (!_isAdministrator()) return new(registryKeyword, false, AdministratorMessage, RequiresAdministrator: true);
        if (!IsValidRegistryKeyword(registryKeyword) || !IsValidValue(targetRegistryValue))
            return new(registryKeyword, false, "属性关键字或目标值无效。");

        await _backupStore.OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (properties, error) = await QueryPropertiesAsync(adapterName, cancellationToken).ConfigureAwait(false);
            if (error is not null) return new(registryKeyword, false, error);
            var property = FindProperty(properties, registryKeyword);
            if (property is null || !HasOption(property, targetRegistryValue))
                return new(registryKeyword, false, "目标值不在此网卡高级属性的合法选项中。");
            if (property.RegistryValue == targetRegistryValue)
                return new(property.RegistryKeyword, true, "此属性已是目标值。");
            if (property.RegistryValue is not { } original || !HasOption(property, original))
                return new(property.RegistryKeyword, false, "无法确认当前值可还原，已取消修改。");

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                _backupStore.SaveOriginal(new(adapterName, property.RegistryKeyword, original,
                    property.DisplayValue, property.DisplayName, DateTimeOffset.UtcNow));
            }
            catch (Exception exception) when (IsBackupException(exception))
            {
                return new(property.RegistryKeyword, false, "无法保存网卡高级属性备份，已取消修改。");
            }

            return await SetPropertyAsync(adapterName, property.RegistryKeyword, targetRegistryValue, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _backupStore.OperationGate.Release();
        }
    }

    public async Task<AdapterTuningChangeResult> RestorePropertyAsync(string adapterName, string registryKeyword,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidAdapterName(adapterName)) return new(registryKeyword, false, InvalidAdapterMessage);
        if (!_isAdministrator()) return new(registryKeyword, false, AdministratorMessage, RequiresAdministrator: true);
        if (!IsValidRegistryKeyword(registryKeyword)) return new(registryKeyword, false, "属性关键字无效。");

        await _backupStore.OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var backups = LoadBackups(adapterName, out var error);
            if (error is not null) return new(registryKeyword, false, error);
            var entry = backups.FirstOrDefault(item => AdapterTuningBackupStore.Matches(item, adapterName, registryKeyword));
            return entry is null
                ? new(registryKeyword, false, "未找到此属性的原始值备份。")
                : await RestoreAsync(adapterName, entry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _backupStore.OperationGate.Release();
        }
    }

    public async Task<AdapterTuningBatchRestoreResult> RestoreAllAsync(string adapterName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidAdapterName(adapterName)) return new(false, InvalidAdapterMessage, []);
        if (!_isAdministrator()) return new(false, AdministratorMessage, [], RequiresAdministrator: true);

        await _backupStore.OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var backups = LoadBackups(adapterName, out var error);
            if (error is not null) return new(false, error, []);
            var results = new List<AdapterTuningChangeResult>();
            foreach (var entry in backups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(await RestoreAsync(adapterName, entry, cancellationToken).ConfigureAwait(false));
            }

            var succeeded = results.All(result => result.Succeeded);
            var message = results.Count == 0 ? "没有待还原的网卡属性。"
                : succeeded ? "已还原全部已备份的网卡属性。" : "部分网卡属性还原失败，已保留对应备份。";
            return new(succeeded, message, results.AsReadOnly());
        }
        finally
        {
            _backupStore.OperationGate.Release();
        }
    }

    private async Task<AdapterTuningChangeResult> RestoreAsync(string adapterName, AdapterTuningBackupEntry entry,
        CancellationToken cancellationToken)
    {
        var (properties, error) = await QueryPropertiesAsync(adapterName, cancellationToken).ConfigureAwait(false);
        if (error is not null) return new(entry.RegistryKeyword, false, error);
        var property = FindProperty(properties, entry.RegistryKeyword);
        if (property is null || !HasOption(property, entry.OriginalRegistryValue))
            return new(entry.RegistryKeyword, false, "原始值已不在此网卡的合法选项中，备份已保留。");

        if (property.RegistryValue != entry.OriginalRegistryValue)
        {
            var result = await SetPropertyAsync(adapterName, property.RegistryKeyword, entry.OriginalRegistryValue, cancellationToken)
                .ConfigureAwait(false);
            if (!result.Succeeded) return result;
        }

        try
        {
            _backupStore.Remove(entry);
        }
        catch (Exception exception) when (IsBackupException(exception))
        {
            return new(property.RegistryKeyword, false, "属性已还原，但无法更新备份文件。");
        }

        return new(property.RegistryKeyword, true, "已还原网卡高级属性。");
    }

    private IReadOnlyList<AdapterTuningBackupEntry> LoadBackups(string adapterName, out string? error)
    {
        try
        {
            error = null;
            return _backupStore.Load().Where(entry => string.Equals(entry.AdapterName, adapterName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch (Exception exception) when (IsBackupException(exception))
        {
            error = BackupReadError;
            return [];
        }
    }

    private async Task<(IReadOnlyList<WifiAdapterTuningProperty> Properties, string? Error)> QueryPropertiesAsync(
        string adapterName, CancellationToken cancellationToken)
    {
        var script = $$"""
            $properties = Get-NetAdapterAdvancedProperty -Name '*' -AllProperties |
                Where-Object { [string]::Equals($_.Name, {{Quote(adapterName)}}, [StringComparison]::OrdinalIgnoreCase) }
            ConvertTo-Json -InputObject @($properties | Select-Object Name, RegistryKeyword, DisplayName, DisplayValue,
                RegistryValue, ValidDisplayValues, ValidRegistryValues) -Compress -Depth 4
            """;
        try
        {
            var result = await RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
            if (!result.Ok) return ([], "无法读取网卡高级属性。");
            return (ParseProperties(result.Output, adapterName), null);
        }
        catch (JsonException)
        {
            return ([], "网卡高级属性输出不是有效的 JSON。");
        }
        catch (Exception exception) when (IsCommandException(exception))
        {
            return ([], "无法运行网卡高级属性查询。");
        }
    }

    private async Task<AdapterTuningChangeResult> SetPropertyAsync(string adapterName, string registryKeyword, string value,
        CancellationToken cancellationToken)
    {
        // 先选中唯一的精确对象，避免 cmdlet 将网卡名称或带星号的注册表关键字解释为通配符。
        var script = $$"""
            $properties = @(Get-NetAdapterAdvancedProperty -Name '*' -AllProperties |
                Where-Object {
                    [string]::Equals($_.Name, {{Quote(adapterName)}}, [StringComparison]::OrdinalIgnoreCase) -and
                    [string]::Equals($_.RegistryKeyword, {{Quote(registryKeyword)}}, [StringComparison]::OrdinalIgnoreCase)
                })
            if ($properties.Count -ne 1) { throw '无法唯一定位网卡高级属性。' }
            if ($properties[0].ValidRegistryValues -cnotcontains {{Quote(value)}}) { throw '目标值不在驱动合法选项中。' }
            Set-NetAdapterAdvancedProperty -InputObject $properties[0] -RegistryValue {{Quote(value)}} -Confirm:$false
            """;
        try
        {
            var result = await RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
            return result.Ok
                ? new(registryKeyword, true, "网卡高级属性已更新。")
                : new(registryKeyword, false, $"网卡高级属性修改失败（系统命令退出码 {result.ExitCode}），原始值备份已保留。");
        }
        catch (Exception exception) when (IsCommandException(exception))
        {
            return new(registryKeyword, false, "无法运行网卡高级属性修改命令，原始值备份已保留。");
        }
    }

    private Task<SystemCommandResult> RunPowerShellAsync(string script, CancellationToken cancellationToken)
    {
        const string preamble = "$ErrorActionPreference = 'Stop'\n$WarningPreference = 'SilentlyContinue'\n$ProgressPreference = 'SilentlyContinue'\n" +
            "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)\n";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(preamble + script));
        return _runner.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
            cancellationToken);
    }

    private static IReadOnlyList<WifiAdapterTuningProperty> ParseProperties(string json, string adapterName)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var items = root.ValueKind switch
        {
            JsonValueKind.Array => root.EnumerateArray().ToArray(),
            JsonValueKind.Object => [root],
            _ => throw new JsonException()
        };
        var properties = new List<WifiAdapterTuningProperty>();
        foreach (var item in items)
        {
            var name = SingleValue(item, "Name");
            var keyword = SingleValue(item, "RegistryKeyword");
            var displayName = SingleValue(item, "DisplayName");
            if (name is not null && !string.Equals(name, adapterName, StringComparison.OrdinalIgnoreCase)) continue;
            if (keyword is null || !IsValidRegistryKeyword(keyword) || string.IsNullOrWhiteSpace(displayName)) continue;
            var kind = Classify(keyword, displayName);
            if (kind is null) continue;

            var values = ReadValues(item, "ValidRegistryValues");
            var labels = ReadValues(item, "ValidDisplayValues");
            if (values.Length == 0 || values.Length != labels.Length ||
                values.Any(value => !IsValidValue(value)) || labels.Any(string.IsNullOrWhiteSpace) ||
                values.Distinct(StringComparer.Ordinal).Count() != values.Length)
                continue;

            var options = values.Zip(labels, (value, label) => new AdapterTuningOption(label!, value!)).ToArray();
            properties.Add(new(kind.Value, keyword, displayName, SingleValue(item, "DisplayValue"),
                SingleValue(item, "RegistryValue"), options));
        }

        return properties.GroupBy(property => property.RegistryKeyword, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single()).OrderBy(property => property.Kind).ToArray();
    }

    private static WifiAdapterTuningPropertyKind? Classify(string keyword, string displayName)
    {
        var unprefixed = keyword.TrimStart('*');
        foreach (var (kind, keywords, _) in PropertyKinds)
            if (keywords.Contains(unprefixed, StringComparer.OrdinalIgnoreCase)) return kind;
        foreach (var (kind, _, labels) in PropertyKinds)
            if (labels.Any(label => displayName.Contains(label, StringComparison.OrdinalIgnoreCase))) return kind;
        return null;
    }

    private static string? SingleValue(JsonElement item, string name)
    {
        var values = ReadValues(item, name);
        return values.Length == 1 ? values[0] : null;
    }

    private static string?[] ReadValues(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value)) return [];
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(ReadScalar).ToArray() : [ReadScalar(value)];
    }

    private static string? ReadScalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };

    private static WifiAdapterTuningProperty? FindProperty(IEnumerable<WifiAdapterTuningProperty> properties, string keyword) =>
        properties.FirstOrDefault(item => string.Equals(item.RegistryKeyword, keyword, StringComparison.OrdinalIgnoreCase));

    private static bool HasOption(WifiAdapterTuningProperty property, string value) =>
        property.Options.Any(option => option.RegistryValue == value);

    private static bool IsValidAdapterName(string? value) =>
        IsValidValue(value) && !value!.Contains('*') && !value.Contains('?');

    private static bool IsValidValue(string? value) => !string.IsNullOrWhiteSpace(value) &&
        !value.Any(character => char.IsControl(character) || character is '\u2028' or '\u2029');

    private static bool IsValidRegistryKeyword(string? keyword) => keyword is { Length: > 0 and <= 256 } &&
        RegistryKeywordPattern.IsMatch(keyword);

    private static string Quote(string value)
    {
        // PowerShell 会将弯引号也解释为字符串分隔符。
        var escaped = value.Replace("'", "''").Replace("‘", "‘‘").Replace("’", "’’")
            .Replace("‚", "‚‚").Replace("‛", "‛‛");
        return "'" + escaped + "'";
    }

    private static bool IsBackupException(Exception exception) => exception is IOException or UnauthorizedAccessException or JsonException;

    private static bool IsCommandException(Exception exception) => exception is Win32Exception or IOException or UnauthorizedAccessException;

    private static bool IsCurrentUserAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool CheckHealthyWiredFallback()
    {
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType != NetworkInterfaceType.Ethernet ||
                    VirtualAdapterMarkers.Any(marker => adapter.Description.Contains(marker, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var properties = adapter.GetIPProperties();
                if (properties.UnicastAddresses.Any(item => IsUsableIpv4(item.Address)) &&
                    properties.GatewayAddresses.Any(item => IsUsableIpv4(item.Address)))
                    return true;
            }
        }
        catch (NetworkInformationException)
        {
            // 无法确认有线出口时按不可用处理。
        }
        return false;
    }

    private static bool IsUsableIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] is > 0 and < 224 && (bytes[0] != 169 || bytes[1] != 254);
    }
}
