using System.Text.Json;
using NetGuardian.Core.SystemCommands;

namespace NetGuardian.Core.Wifi;

public sealed record WifiDeviceStatus(string InstanceId, string Name, int ProblemCode, string? AdapterName = null);

/// <summary>仅在接口缺失或已明确禁用时查询设备故障。</summary>
public sealed class WifiDeviceInspector(ISystemCommandRunner commands)
{
    public async Task<WifiDeviceStatus?> FindFaultAsync(CancellationToken cancellationToken = default, string? adapterName = null)
    {
        const string script = """
            $ErrorActionPreference='Stop'
            $aliases = @{}
            Get-CimInstance Win32_NetworkAdapter | Where-Object PNPDeviceID | ForEach-Object { $aliases[$_.PNPDeviceID] = $_.NetConnectionID }
            Get-CimInstance Win32_PnPEntity -Filter "PNPClass='Net'" | Where-Object {
                $_.Present -eq $true -and $_.PNPDeviceID -match '^(PCI|USB)\\' -and
                $_.Name -match 'Wi-Fi|Wireless|802\.11|MT792[0-9]' -and $_.ConfigManagerErrorCode -ne 0
            } | Select-Object @{n='InstanceId';e={$_.PNPDeviceID}},Name,@{n='ProblemCode';e={$_.ConfigManagerErrorCode}},@{n='AdapterName';e={$aliases[$_.PNPDeviceID]}} | ConvertTo-Json -Compress
            """;
        var result = await commands.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], cancellationToken);
        return result.Ok ? Parse(result.Output, adapterName) : null;
    }

    /// <summary>只在设备启用后的复核中解析接口别名，避免把其他可用接口当作恢复目标。</summary>
    internal async Task<string?> FindInstanceAsync(string adapterName, CancellationToken cancellationToken)
    {
        const string script = """
            $ErrorActionPreference='Stop'
            Get-CimInstance Win32_NetworkAdapter | Where-Object { $_.NetConnectionID -and $_.PNPDeviceID } |
                Select-Object @{n='AdapterName';e={$_.NetConnectionID}},@{n='InstanceId';e={$_.PNPDeviceID}} | ConvertTo-Json -Compress
            """;
        var result = await commands.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], cancellationToken);
        return result.Ok ? Match(result.Output, adapterName, faultOnly: false)?.InstanceId : null;
    }

    public static WifiDeviceStatus? Parse(string json, string? adapterName = null) =>
        Match(json, adapterName, faultOnly: true);

    private static WifiDeviceStatus? Match(string json, string? adapterName, bool faultOnly)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var devices = json.TrimStart().StartsWith('[')
                ? JsonSerializer.Deserialize<WifiDeviceStatus?[]>(json, options)
                : [JsonSerializer.Deserialize<WifiDeviceStatus>(json, options)];
            // 不用另一张故障设备覆盖指定接口，也不在多个故障设备中任意选取一个执行启用。
            var matches = (devices ?? []).OfType<WifiDeviceStatus>()
                .Where(device => !string.IsNullOrWhiteSpace(device.InstanceId)
                    && (!faultOnly || (device.ProblemCode > 0 && !string.IsNullOrWhiteSpace(device.Name)))
                    && (adapterName is null || string.Equals(adapterName, device.AdapterName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(adapterName, device.InstanceId, StringComparison.OrdinalIgnoreCase))).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        catch (JsonException) { return null; }
    }
}
