using NetGuardian.Core.SystemCommands;
using System.Net.NetworkInformation;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public sealed partial class NetshWifiClient : IWifiClient
{
    private readonly ISystemCommandRunner _commands;
    private readonly IWifiRadioController _radio;
    public string? LastConnectionFailure { get; private set; }
    public string? LastAdapterEnableFailure { get; private set; }

    public NetshWifiClient(ISystemCommandRunner? commands = null, IWifiRadioController? radio = null)
    {
        _commands = commands ?? CreateCommandRunner();
        _radio = radio ?? new NativeWifiScanner();
    }

    private static ProcessCommandRunner CreateCommandRunner()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // netsh 在不同 Windows 版本上可能输出 UTF-8 或系统 OEM 编码。
        var codePage = OperatingSystem.IsWindows() ? (int)GetOEMCP() : 65001;
        var fallback = Encoding.GetEncoding(codePage);
        return new ProcessCommandRunner(outputEncoding: Encoding.UTF8,
            outputDecoder: bytes => NetshOutputDecoder.Decode(bytes, fallback));
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    public async Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunNetshAsync(["wlan", "show", "networks", "mode=bssid"], cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Wi-Fi 扫描命令失败（退出码 {result.ExitCode}）。{Environment.NewLine}{result.Output}");
        return ParseScanOutput(result.Output);
    }

    // netsh show networks 仅读取 Windows WLAN 服务缓存，不发起主动射频扫描。
    public async Task<IReadOnlyList<WifiNetwork>> GetCachedNetworksAsync(CancellationToken cancellationToken = default)
    {
        try { return await ScanAsync(cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { return []; }
    }

    public async Task<string?> GetCurrentSsidAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunNetshAsync(["wlan", "show", "interfaces"], cancellationToken);
        return ParseCurrentSsid(result.Output);
    }

    public Task<WifiConnectionInfo> GetConnectionInfoAsync(CancellationToken cancellationToken = default) =>
        ReadConnectionAsync(null, cancellationToken);

    public Task<WifiConnectionInfo> GetConnectionAfterDisconnectAsync(string adapterName, CancellationToken cancellationToken) =>
        ReadConnectionAsync(adapterName, cancellationToken);

    private async Task<WifiConnectionInfo> ReadConnectionAsync(string? disconnectedAdapter, CancellationToken cancellationToken)
    {
        var result = await RunNetshAsync(["wlan", "show", "interfaces"], cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.ExitCode != 0) return new(false, false, Error: $"Windows 查询失败（退出码 {result.ExitCode}）：{result.Output}");
        var info = ParseConnectionInfo(result.Output, disconnectedAdapter);
        if (!info.Connected) return info;
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item =>
            item.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && item.Name == info.AdapterName);
        var ipv4 = adapter?.GetIPProperties().UnicastAddresses.FirstOrDefault(item =>
            item.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address.ToString();
        return info with { Ipv4 = ipv4 };
    }

    private static IEnumerable<Dictionary<string, string>> ParseInterfaces(string output)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? radioKey = null;
        foreach (var line in SplitLines(output))
        {
            var parts = line.TrimStart().Split(':', 2);
            if (parts.Length != 2)
            {
                // 无线电状态的第二行没有字段名，仅接收紧随该字段的续行。
                if (radioKey is not null) fields[radioKey] += "\n" + line.Trim();
                radioKey = null;
                continue;
            }
            var key = parts[0].Trim();
            if ((key.Equals("Name", StringComparison.OrdinalIgnoreCase) || key == "名称") && fields.Count > 0)
            {
                yield return fields;
                fields = new(StringComparer.OrdinalIgnoreCase);
            }
            fields[key] = ReadNameValue(parts[1]);
            radioKey = key.Equals("Radio status", StringComparison.OrdinalIgnoreCase) || key == "无线电状态" ? key : null;
        }
        yield return fields;
    }

    public static WifiConnectionInfo ParseConnectionInfo(string output, string? disconnectedAdapter = null)
    {
        var connections = ParseInterfaces(output).Select(values =>
        {
            string? ReadRaw(params string[] keys)
            {
                foreach (var key in keys)
                {
                    if (values.TryGetValue(key, out var found) && !string.IsNullOrWhiteSpace(found))
                    {
                        return found;
                    }
                }
                return null;
            }

            string? Read(params string[] keys) => ReadRaw(keys)?.Trim();

            var state = Read("State", "状态");
            var rawSsid = ReadRaw("SSID", "SSID 名称");
            var connected = (state?.Equals("connected", StringComparison.OrdinalIgnoreCase) == true || state == "已连接")
                && !string.IsNullOrWhiteSpace(rawSsid);
            var signal = Regex.Match(Read("Signal", "信号") ?? "", @"\d+");
            var channelMatch = Regex.Match(Read("Channel", "信道") ?? "", @"^[0-9]+$");
            int? channel = connected && channelMatch.Success && int.TryParse(channelMatch.Value, out var ch) ? ch : null;
            var band = connected ? Read("Band", "频段") : null;
            var inferred = connected && string.IsNullOrWhiteSpace(band);
            if (inferred && channel is { } c)
            {
                band = InferBandFromChannel(c);
            }

            return new WifiConnectionInfo(
                ReadSucceeded: connected || state?.ToLowerInvariant() is "disconnected" or "已断开连接" or "已断开" or "未连接",
                Connected: connected,
                Ssid: connected ? rawSsid : null,
                AdapterName: Read("Name", "名称"),
                SignalPercent: connected && signal.Success && int.TryParse(signal.Value, out var percent)
                    ? Math.Clamp(percent, 0, 100) : null,
                Authentication: connected ? Read("Authentication", "身份验证") : null,
                Encryption: connected ? Read("Cipher", "密码") : null,
                Bssid: connected ? Read("AP BSSID", "BSSID", "AP MAC") : null,
                RadioType: connected ? Read("Radio type", "无线电类型") : null,
                Band: band,
                Channel: channel,
                ReceiveRateMbps: connected ? ParseRateMbps(Read("Receive rate (Mbps)", "接收速率(Mbps)", "接收速率 (Mbps)")) : null,
                TransmitRateMbps: connected ? ParseRateMbps(Read("Transmit rate (Mbps)", "传输速率(Mbps)", "传输速率 (Mbps)")) : null)
            {
                BandInferred = inferred && band != null,
                WindowsProfileName = connected ? ReadRaw("Profile", "配置文件") : null
            };
        }).ToList();
        // 已连接或状态不明的接口优先，不能在用户切网时抢回关联。全部空闲时精确选择原接口。
        return connections.FirstOrDefault(item => item.Connected) ?? connections.FirstOrDefault(item => item.AdapterName is not null && !item.ReadSucceeded)
            ?? connections.FirstOrDefault(item => disconnectedAdapter is not null && item.ReadSucceeded
                && string.Equals(item.AdapterName, disconnectedAdapter, StringComparison.OrdinalIgnoreCase))
            ?? connections.FirstOrDefault(item => item.ReadSucceeded)
            ?? new(false, false, Error: "未能识别无线接口状态。");
    }

    public async Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunNetshAsync(["wlan", "show", "interfaces"], cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var parsed = ReadDiagnostics(result);
        if (parsed.AdapterPresent) return parsed;

        // 接口运行状态只描述链路，不能据此断言管理状态或借用其他接口的开关。
        var adapter = GetPrimaryWifiInterface();
        return adapter is null ? parsed : parsed with
        {
            AdapterName = adapter.Name,
            AdapterPresent = true,
            AdapterUp = adapter.OperationalStatus == OperationalStatus.Up
        };
    }

    internal static WifiAdapterDiagnostics ReadDiagnostics((int ExitCode, string Output) result, string? target = null) =>
        result.ExitCode == 0 ? ParseInterfaceDiagnostics(result.Output, target)
            : new(null, false, false, null, null, null, $"netsh 查询无线接口失败（退出码 {result.ExitCode}），管理状态未知。");

    public async Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken cancellationToken = default)
    {
        return (await GetProfileInventoryAsync(cancellationToken)).Names;
    }

    public async Task<WifiProfileInventory> GetProfileInventoryAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunNetshAsync(["wlan", "show", "profiles"], cancellationToken);
        return result.ExitCode == 0
            ? new WifiProfileInventory(true, ParseProfileNames(result.Output))
            : new WifiProfileInventory(false, [], result.Output);
    }

    public async Task<SavedWifiProfileInventory> GetSavedProfilesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var inventory = await GetProfileInventoryAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!inventory.Success) return new(false, [], inventory.Error);
        var names = inventory.Names.Where(SavedWifiProfileImporter.IsImportableProfileName).ToArray();
        var details = new (SavedWifiProfile? Profile, string? Error)[names.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, names.Length), new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellationToken
        }, async (index, token) => details[index] = await ReadSavedProfileAsync(names[index], token));
        cancellationToken.ThrowIfCancellationRequested();

        var profiles = details.Select(detail => detail.Profile).OfType<SavedWifiProfile>().ToList();
        var skippedCount = names.Length - profiles.Count;
        var warning = details.FirstOrDefault(detail => detail.Error is not null).Error;
        return profiles.Count == 0 && skippedCount > 0
            ? new(false, [], warning, skippedCount)
            : new(true, profiles, SkippedCount: skippedCount, Warning: warning);
    }

    private async Task<(SavedWifiProfile? Profile, string? Error)> ReadSavedProfileAsync(
        string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // 此命令只查询配置元数据。
            var result = await RunNetshAsync(["wlan", "show", "profile", $"name={name}"], cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var ssid = result.ExitCode == 0 ? ParseProfileSsid(result.Output) : null;
            if (ssid is null)
                return (null, $"无法读取无线配置“{name}”（退出码 {result.ExitCode}）。{result.Output}");
            var authentication = ParseSavedProfileAuthentication(result.Output);
            return (new(name, ssid, authentication), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return (null, $"无法读取无线配置“{name}”。{ex.Message}");
        }
    }

    /// <summary>解析 netsh wlan show profile 的完整安全组合（认证、加密/密码、802.1X 与安全密钥），无法确认明文开放时拒绝标为 Open。</summary>
    internal static string ParseSavedProfileAuthentication(string output)
    {
        string? authentication = null;
        string? cipher = null;
        string? securityKey = null;
        string? oneX = null;

        foreach (var rawLine in SplitLines(output))
        {
            var parts = rawLine.Split(':', 2);
            if (parts.Length != 2) continue;
            var key = parts[0].Trim();
            var value = parts[1].Trim();
            if (authentication is null && (key.Equals("Authentication", StringComparison.OrdinalIgnoreCase) || key == "身份验证"))
                authentication = value;
            else if (cipher is null && (key.Equals("Cipher", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Encryption", StringComparison.OrdinalIgnoreCase)
                || key == "密码" || key == "加密"))
                cipher = value;
            else if (securityKey is null && (key.Equals("Security key", StringComparison.OrdinalIgnoreCase) || key == "安全密钥"))
                securityKey = value;
            else if (oneX is null && key.Contains("802.1X", StringComparison.OrdinalIgnoreCase))
                oneX = value;
        }

        var auth = authentication ?? "";
        var oneXEnabled = !string.IsNullOrWhiteSpace(oneX)
            && (oneX.Equals("Enabled", StringComparison.OrdinalIgnoreCase)
                || oneX.Equals("Yes", StringComparison.OrdinalIgnoreCase)
                || oneX.Equals("True", StringComparison.OrdinalIgnoreCase)
                || oneX.Contains("启用", StringComparison.OrdinalIgnoreCase)
                || oneX == "是");
        if (oneXEnabled)
        {
            return string.IsNullOrWhiteSpace(auth) ? "802.1X" : $"{auth}-802.1X";
        }

        if (WifiAuthenticationPolicy.Classify(auth) == WifiAuthKind.Open)
        {
            var hasExplicitNoneCipher = !string.IsNullOrWhiteSpace(cipher)
                && (cipher.Equals("None", StringComparison.OrdinalIgnoreCase) || cipher == "无");
            var hasPresentKey = !string.IsNullOrWhiteSpace(securityKey)
                && (securityKey.Equals("Present", StringComparison.OrdinalIgnoreCase) || securityKey == "存在");
            if (!hasExplicitNoneCipher)
            {
                return string.IsNullOrWhiteSpace(cipher) ? "Open-Unknown" : $"Open-{cipher}";
            }
            if (hasPresentKey)
            {
                return "Open-Keyed";
            }
            return "Open";
        }

        return auth;
    }

    public Task<bool> TryEnableWifiAdapterAsync(string? adapterName, CancellationToken cancellationToken = default) =>
        TryEnableWifiAdapterAsync(adapterName, static () => true, cancellationToken);

    public async Task<bool> TryEnableWifiAdapterAsync(string? adapterName, Func<bool> beforeWrite, CancellationToken cancellationToken)
    {
        LastAdapterEnableFailure = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (adapterName?.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) == true
            || adapterName?.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (!beforeWrite()) return false;
            var enabled = await _commands.RunAsync("pnputil.exe", ["/enable-device", adapterName], cancellationToken);
            if (!enabled.Ok) LastAdapterEnableFailure = $"PnP 设备启用失败（退出码 {enabled.ExitCode}）：{enabled.Output}";
            return enabled.Ok;
        }
        var target = string.IsNullOrWhiteSpace(adapterName) ? null : adapterName.Trim();
        var query = await RunNetshAsync(["wlan", "show", "interfaces"], cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = ReadDiagnostics(query, target);
        if (diagnostics.AdapterEnabled is null || diagnostics.AdapterName is not { } name)
        {
            LastAdapterEnableFailure = diagnostics.Detail;
            return false;
        }
        if (diagnostics.HardwareRadioOn == false)
        {
            LastAdapterEnableFailure = "硬件无线电已关闭，未修改无线接口。";
            return false;
        }
        if (diagnostics.AdapterEnabled == false)
        {
            if (!beforeWrite()) return false;
            var result = await RunNetshAsync(["interface", "set", "interface", $"name={name}", "admin=enabled"], cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.ExitCode != 0)
            {
                LastAdapterEnableFailure = $"接口启用失败（退出码 {result.ExitCode}）：{result.Output}";
                return false;
            }
        }
        if (diagnostics.SoftwareRadioOn != false) return true;
        if (_radio.TryEnableSoftwareRadio(name, beforeWrite, cancellationToken)) return true;
        LastAdapterEnableFailure = _radio.LastRadioFailure ?? "软件无线电启用失败。";
        return false;
    }

    public async Task<string?> GetSavedPasswordAsync(string ssid, CancellationToken cancellationToken = default)
    {
        var result = await RunNetshAsync(["wlan", "show", "profile", $"name={ssid}", "key=clear"], cancellationToken);
        var password = result.ExitCode == 0 && ssid.Equals(ParseProfileSsid(result.Output), StringComparison.Ordinal)
            ? ParseSavedPassword(result.Output) : null;
        if (!string.IsNullOrWhiteSpace(password))
        {
            return password;
        }

        var profilesResult = await RunNetshAsync(["wlan", "show", "profiles"], cancellationToken);
        foreach (var profileName in ParseProfileNames(profilesResult.Output))
        {
            var profileResult = await RunNetshAsync(["wlan", "show", "profile", $"name={profileName}"], cancellationToken);
            var profileSsid = ParseProfileSsid(profileResult.Output);
            if (profileResult.ExitCode != 0 || !ssid.Equals(profileSsid, StringComparison.Ordinal))
            {
                continue;
            }

            var keyResult = await RunNetshAsync(["wlan", "show", "profile", $"name={profileName}", "key=clear"], cancellationToken);
            password = keyResult.ExitCode == 0 && ssid.Equals(ParseProfileSsid(keyResult.Output), StringComparison.Ordinal)
                ? ParseSavedPassword(keyResult.Output) : null;
            if (!string.IsNullOrWhiteSpace(password))
            {
                return password;
            }
        }

        return null;
    }

    public Task<WifiSavedProfileHandle?> SaveTemporaryProfileAsync(string profileName, string ssid, string? password,
        string authentication, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Netsh profile saving is deprecated due to plaintext password risk. Use NativeWifiScanner instead.");

    public Task<WifiSavedProfileHandle?> SaveFinalProfileAsync(string profileName, string ssid, string? password,
        string authentication, bool automatic, bool allowOverwrite, Guid? preferredInterfaceGuid = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Netsh profile saving is deprecated due to plaintext password risk. Use NativeWifiScanner instead.");

    public async Task<bool> ConnectAsync(string ssid, CancellationToken cancellationToken = default)
    {
        return await ConnectProfileAsync(ssid, ssid, cancellationToken);
    }

    public async Task<bool> ConnectProfileAsync(string profileName, string ssid, CancellationToken cancellationToken = default)
    {
        LastConnectionFailure = null;
        // 配置已保存真实 SSID；netsh 的 ssid 文本参数在系统代码页下可能误转换中文。
        var result = await RunNetshAsync(["wlan", "connect", $"name={profileName}"], cancellationToken);
        if (result.ExitCode != 0) LastConnectionFailure = $"netsh 退出码 {result.ExitCode}：{result.Output}";
        return result.ExitCode == 0;
    }

    public Task<WifiProfileDeleteResult> DeleteExactProfileAsync(WifiSavedProfileHandle handle, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Netsh profile deletion is disabled in favor of exact native interface deletion. Use NativeWifiScanner instead.");

    internal static bool IsExactName(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.IndexOfAny(['*', '?', '"', '\r', '\n', '\0']) < 0;

    public async Task<bool> DisconnectOnInterfaceAsync(string adapterName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsExactName(adapterName)) return false;
        var result = await RunNetshAsync(["wlan", "disconnect", $"interface={adapterName}"], cancellationToken);
        return result.ExitCode == 0;
    }

    public async Task<bool> ConnectOnInterfaceAsync(string adapterName, string profileName, string ssid,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastConnectionFailure = null;
        if (!IsExactName(adapterName) || !IsExactName(profileName) || SavedWifiProfileImporter.IsTemporaryVerifyProfileName(profileName))
        {
            LastConnectionFailure = "无法确认原无线接口或配置名称。";
            return false;
        }
        var result = await RunNetshAsync(["wlan", "connect", $"name={profileName}", $"interface={adapterName}"], cancellationToken);
        if (result.ExitCode != 0) LastConnectionFailure = $"netsh 退出码 {result.ExitCode}：{result.Output}";
        return result.ExitCode == 0;
    }

    public async Task<bool> DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunNetshAsync(["wlan", "disconnect"], cancellationToken);
        return result.ExitCode == 0;
    }

    public static string? ParseCurrentSsid(string output)
    {
        foreach (var rawLine in SplitLines(output))
        {
            var line = rawLine.TrimStart();
            if (line.Contains("BSSID", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Regex.IsMatch(line, @"(^|\s)(SSID|SSID 名称)\s*:", RegexOptions.IgnoreCase))
            {
                var value = ReadNameValue(line.Split(':', 2).Last());
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        return null;
    }

    public static WifiAdapterDiagnostics ParseInterfaceDiagnostics(string output) =>
        ParseInterfaceDiagnostics(output, null);

    private static WifiAdapterDiagnostics ParseInterfaceDiagnostics(string output, string? target)
    {
        WifiAdapterDiagnostics? best = null;
        foreach (var fields in ParseInterfaces(output))
        {
            string? Read(string english, string chinese) =>
                (fields.GetValueOrDefault(english) ?? fields.GetValueOrDefault(chinese))?.Trim();

            var name = Read("Name", "名称");
            if (string.IsNullOrWhiteSpace(name) || (target is not null &&
                !name.Equals(target, StringComparison.OrdinalIgnoreCase))) continue;

            var state = Read("State", "状态");
            var normalized = state?.ToLowerInvariant();
            var connected = normalized is "connected" or "已连接";
            bool? enabled = normalized switch
            {
                "connected" or "已连接" or "disconnected" or "已断开连接" or "已断开"
                    or "associating" or "authenticating" or "discovering" or "disconnecting"
                    or "正在关联" or "正在进行身份验证" or "正在身份验证" or "正在发现" or "正在断开连接" => true,
                "disabled" or "已禁用" or "禁用" => false,
                _ => null
            };
            var radio = Read("Radio status", "无线电状态") ?? "";
            var current = new WifiAdapterDiagnostics(name, true, connected,
                ParseRadioFlag(radio, "Hardware", "硬件"), ParseRadioFlag(radio, "Software", "软件"),
                state, enabled is null ? "无法解析无线接口状态，管理状态未知。" : "", AdapterEnabled: enabled);

            // 优先已连接，其次选已启用且无需打开无线电的接口，字段始终取自同一段。
            if (connected) return current;
            if (best is null || Priority(current) > Priority(best)) best = current;
        }

        return best ?? new(null, false, false, null, null, null, "未能识别目标无线接口，管理状态未知。");

        static int Priority(WifiAdapterDiagnostics value) => value.AdapterEnabled switch
        {
            true when value.HardwareRadioOn != false && value.SoftwareRadioOn != false => 3,
            true => 2,
            false => 1,
            null => 0
        };
    }

    public static IReadOnlyList<WifiNetwork> ParseScanOutput(string output)
    {
        var networks = new List<WifiNetwork>();
        var current = new MutableNetwork();

        foreach (var rawLine in SplitLines(output))
        {
            var line = rawLine.TrimStart();
            var ssidMatch = SsidRegex().Match(line);
            if (ssidMatch.Success)
            {
                AddCurrent();
                var ssid = ssidMatch.Groups.Values
                    .Skip(1)
                    .Select(group => group.Value)
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
                current = new MutableNetwork { Ssid = ssid };
                continue;
            }

            if (string.IsNullOrWhiteSpace(current.Ssid) || !line.Contains(':'))
            {
                continue;
            }

            var parts = line.Split(':', 2);
            var key = parts[0].Trim();
            var value = parts[1].Trim();
            if (key.StartsWith("Signal", StringComparison.OrdinalIgnoreCase) || key.StartsWith("信号", StringComparison.OrdinalIgnoreCase))
            {
                var signalMatch = Regex.Match(value, @"\d+");
                if (signalMatch.Success)
                {
                    current.Signal = int.Parse(signalMatch.Value);
                }
            }
            else if (key.StartsWith("Authentication", StringComparison.OrdinalIgnoreCase) || key.StartsWith("身份验证", StringComparison.OrdinalIgnoreCase))
            {
                current.Authentication = value;
            }
            else if (key.StartsWith("Encryption", StringComparison.OrdinalIgnoreCase) || key.StartsWith("加密", StringComparison.OrdinalIgnoreCase))
            {
                current.Encryption = value;
            }
        }

        AddCurrent();
        return networks
            .GroupBy(network => network.Ssid)
            .Select(group => group.OrderByDescending(network => network.SignalPercent).First())
            .OrderByDescending(network => network.SignalPercent)
            .ThenBy(network => network.Ssid)
            .ToList();

        void AddCurrent()
        {
            if (!string.IsNullOrWhiteSpace(current.Ssid))
            {
                var encryption = current.Encryption.Trim();
                var hasEncryption = !string.IsNullOrEmpty(encryption)
                    && !encryption.Equals("None", StringComparison.OrdinalIgnoreCase)
                    && !encryption.Equals("无", StringComparison.OrdinalIgnoreCase);
                var authLooksOpen = WifiAuthenticationPolicy.Classify(current.Authentication) == WifiAuthKind.Open;
                var isSecure = hasEncryption || !authLooksOpen;
                networks.Add(new WifiNetwork(
                    current.Ssid,
                    current.Signal,
                    current.Authentication,
                    current.Encryption,
                    isSecure,
                    true));
            }
        }
    }

    public static string? ParseSavedPassword(string output)
    {
        foreach (var rawLine in SplitLines(output))
        {
            var line = rawLine.Trim();
            if (!line.Contains(':'))
            {
                continue;
            }

            var parts = line.Split(':', 2);
            var key = parts[0].Trim();
            var value = parts[1].Trim();
            if (key.Contains("Key Content", StringComparison.OrdinalIgnoreCase)
                || key.Contains("关键内容", StringComparison.OrdinalIgnoreCase)
                || key.Contains("密钥内容", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        return null;
    }

    public static IReadOnlyList<string> ParseProfileNames(string output)
    {
        return SplitLines(output)
            .Select(line => line.TrimStart())
            .Where(line => line.Contains(':'))
            .Select(line => line.Split(':', 2))
            .Where(parts => parts[0].Contains("All User Profile", StringComparison.OrdinalIgnoreCase)
                || parts[0].Contains("User Profile", StringComparison.OrdinalIgnoreCase)
                || parts[0].Contains("所有用户配置文件", StringComparison.OrdinalIgnoreCase)
                || parts[0].Contains("用户配置文件", StringComparison.OrdinalIgnoreCase))
            .Select(parts => ReadNameValue(parts[1]))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static string? ParseProfileSsid(string output)
    {
        foreach (var rawLine in SplitLines(output))
        {
            var line = rawLine.TrimStart();
            if (!line.Contains(':'))
            {
                continue;
            }

            var parts = line.Split(':', 2);
            var key = parts[0].Trim();
            var value = ReadNameValue(parts[1]);
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"')
                || (value[0] == '“' && value[^1] == '”'))) value = value[1..^1];
            if (key.Equals("SSID name", StringComparison.OrdinalIgnoreCase)
                || key.Equals("SSID 名称", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        return null;
    }

    private static IEnumerable<string> SplitLines(string value)
    {
        return value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    // netsh 在冒号后固定添加一个格式空格，其余空格属于网络或配置名称。
    private static string ReadNameValue(string value) => value.StartsWith(' ') ? value[1..] : value;

    private static string? InferBandFromChannel(int channel) => channel switch
    {
        >= 1 and <= 14 => "2.4 GHz",
        >= 32 and <= 177 => "5 GHz",
        > 177 => "6 GHz",
        _ => null
    };

    private static double? ParseRateMbps(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = Regex.Match(raw, @"^[0-9]+(?:\.[0-9]+)?$");
        return m.Success && double.TryParse(m.Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var rate) && double.IsFinite(rate)
            ? rate
            : null;
    }

    private static bool? ParseRadioFlag(string line, string englishKey, string chineseKey)
    {
        var match = Regex.Match(line, $@"(?:{englishKey}|{chineseKey})[ \t]*(on|off|打开|开启|启用|关闭|禁用)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() is "on" or "打开" or "开启" or "启用" : null;
    }

    private static NetworkInterface? GetPrimaryWifiInterface()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .OrderByDescending(item => item.OperationalStatus == OperationalStatus.Up)
            .ThenBy(item => item.Name)
            .FirstOrDefault();
    }

    public static string BuildWlanProfileXml(string ssid, string? password, string authentication)
    {
        return BuildWlanProfileXml(ssid, ssid, password, authentication);
    }

    public static string BuildWlanProfileXml(string profileName, string ssid, string? password, string authentication, bool automatic = false)
    {
        var escapedProfileName = SecurityElement.Escape(profileName) ?? profileName;
        var escapedSsid = SecurityElement.Escape(ssid) ?? ssid;
        var kind = WifiAuthenticationPolicy.Classify(authentication);
        if (kind == WifiAuthKind.Unsupported)
        {
            throw new NotSupportedException($"暂不支持直接写入“{authentication}”认证类型的无线配置，请先通过 Windows 系统连接。");
        }

        if (!WifiAuthenticationPolicy.IsPasswordValid(kind, password))
        {
            throw new ArgumentException(
                kind == WifiAuthKind.Open ? "开放网络不需要密码。" : "加密网络必须提供有效密码（不可全为空格）。",
                nameof(password));
        }

        var (xmlAuth, xmlEncryption) = WifiAuthenticationPolicy.GetXmlSecurity(kind);
        var security = kind == WifiAuthKind.Open
            ? $"""
                    <authEncryption>
                        <authentication>{xmlAuth}</authentication>
                        <encryption>{xmlEncryption}</encryption>
                        <useOneX>false</useOneX>
                    </authEncryption>
              """
            : $"""
                    <authEncryption>
                        <authentication>{xmlAuth}</authentication>
                        <encryption>{xmlEncryption}</encryption>
                        <useOneX>false</useOneX>
                    </authEncryption>
                    <sharedKey>
                        <keyType>passPhrase</keyType>
                        <protected>false</protected>
                        <keyMaterial>{SecurityElement.Escape(password) ?? password}</keyMaterial>
                    </sharedKey>
              """;

        return $$"""
            <?xml version="1.0"?>
            <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
                <name>{{escapedProfileName}}</name>
                <SSIDConfig>
                    <SSID>
                        <name>{{escapedSsid}}</name>
                    </SSID>
                </SSIDConfig>
                <connectionType>ESS</connectionType>
                <connectionMode>{{(automatic ? "auto" : "manual")}}</connectionMode>
                <MSM>
                    <security>
            {{security}}
                    </security>
                </MSM>
            </WLANProfile>
            """;
    }

    private async Task<(int ExitCode, string Output)> RunNetshAsync(string[] arguments, CancellationToken cancellationToken)
    {
        // 读取器兼容 UTF-8 与系统 OEM 编码，不修改用户的控制台代码页。
        var result = await _commands.RunAsync("netsh.exe", arguments, cancellationToken);
        return (result.ExitCode, result.Output);
    }

    [GeneratedRegex(@"^SSID\s+\d+\s*: ?(.*)$|^SSID\s*\d*\s*名称\s*: ?(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex SsidRegex();

    private sealed class MutableNetwork
    {
        public string Ssid { get; init; } = "";
        public int Signal { get; set; }
        public string Authentication { get; set; } = "";
        public string Encryption { get; set; } = "";
    }
}

/// <summary>AdapterUp 只表示链路已连接，AdapterEnabled 表示管理启用状态，未知时为 null。</summary>
public sealed record WifiAdapterDiagnostics(
    string? AdapterName,
    bool AdapterPresent,
    bool AdapterUp,
    bool? HardwareRadioOn,
    bool? SoftwareRadioOn,
    string? State,
    string Detail,
    string? DeviceInstanceId = null,
    int? ProblemCode = null,
    bool? AdapterEnabled = null);
