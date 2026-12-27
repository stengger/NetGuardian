using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using NetGuardian.Core.SystemCommands;

namespace NetGuardian.Core.Diagnostics;

/// <summary>Windows 下的纯只读无人值守环境探针实现。</summary>
public sealed class WindowsUnattendedHealthEnvironment : IUnattendedHealthEnvironment
{
    private static readonly Regex SafeIdentifierRegex = new(@"^[A-Za-z0-9_.-]{1,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex PowerCfgAcLine = new(
        @"(?:Current AC Power Setting Index|当前交流电源设置索引)\s*[:：]\s*0x(?<hex>[0-9a-fA-F]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly ISystemCommandRunner _commands;
    private readonly string _machineDirectory;

    public WindowsUnattendedHealthEnvironment(ISystemCommandRunner? commands = null, string? machineDirectory = null)
    {
        _commands = commands ?? ProcessCommandRunner.CreateWindowsDefault();
        _machineDirectory = string.IsNullOrWhiteSpace(machineDirectory) ? GuardianPaths.MachineDirectory : machineDirectory;
    }

    public static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && SafeIdentifierRegex.IsMatch(value.Trim());

    public bool IsCurrentProcessAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public MachineSettingsReadResult ReadMachineSettings()
    {
        var path = Path.Combine(_machineDirectory, "settings.json");
        try
        {
            // File.Exists 会把拒绝访问也报告为不存在。
            _ = File.GetAttributes(path);
            var store = new SettingsStore(path);
            return store.TryLoadPrimary(out var settings)
                ? new MachineSettingsReadResult(true, true, settings)
                : new MachineSettingsReadResult(true, false, null, "无法读取或解析机器级 settings.json");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new MachineSettingsReadResult(false, true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            return new MachineSettingsReadResult(true, false, null, ex.Message);
        }
    }

    public bool IsProtectedInstallPath(string? executePath) =>
        IsPathUnderProtectedRoots(
            executePath,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

    internal static bool IsPathUnderProtectedRoots(string? executePath, params string[] roots)
    {
        if (string.IsNullOrWhiteSpace(executePath)) return false;
        try
        {
            var full = Path.GetFullPath(executePath.Trim().Trim('"'));
            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public async Task<ScheduledTaskInspection> QueryScheduledTaskAsync(string taskName, CancellationToken cancellationToken)
    {
        if (!IsValidIdentifier(taskName))
        {
            return new ScheduledTaskInspection(taskName, false, false, false, null, null, null, null, "Invalid task name.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return new ScheduledTaskInspection(taskName, false, false, false, null, null, null, null, "Windows only.");
        }

        var script = BuildScheduledTaskQueryScript(taskName);

        var result = await _commands.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return new ScheduledTaskInspection(taskName, false, false, false, null, null, null, null, FirstErrorLine(result.Output));
        }

        return ParseScheduledTaskJson(taskName, result.Output);
    }

    internal static string BuildScheduledTaskQueryScript(string taskName) => $$"""
            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
            $ErrorActionPreference='Stop'
            try {
                $t = Get-ScheduledTask -TaskName '{{taskName}}' -TaskPath '\' -ErrorAction Stop
            } catch {
                $msg = $_.Exception.Message
                if ($msg -match 'No MSFT_ScheduledTask|cannot find|找不到|不存在') {
                    '{"Exists":false}'
                    exit 0
                }
                throw
            }
            $a = $t.Actions | Select-Object -First 1
            [pscustomobject]@{
                Exists = $true
                Enabled = ($t.Settings.Enabled -ne $false -and $t.State.ToString() -ne 'Disabled')
                State = $t.State.ToString()
                ExecutePath = if ($a) { [string]$a.Execute } else { $null }
                Arguments = if ($a) { [string]$a.Arguments } else { $null }
                PrincipalUserId = if ($t.Principal) { [string]$t.Principal.UserId } else { $null }
            } | ConvertTo-Json -Compress
            """;

    internal static ScheduledTaskInspection ParseScheduledTaskJson(string taskName, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ScheduledTaskInspection(taskName, false, false, false, null, null, null, null, "Empty output.");
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var exists = root.TryGetProperty("Exists", out var exProp) && exProp.ValueKind == JsonValueKind.True;
            if (!exists)
            {
                return new ScheduledTaskInspection(taskName, true, false, false, null, null, null, null);
            }

            var enabled = root.TryGetProperty("Enabled", out var enProp) && enProp.ValueKind == JsonValueKind.True;
            var state = root.TryGetProperty("State", out var stProp) && stProp.ValueKind == JsonValueKind.String ? stProp.GetString() : null;
            var execPath = root.TryGetProperty("ExecutePath", out var epProp) && epProp.ValueKind == JsonValueKind.String ? epProp.GetString() : null;
            var arguments = root.TryGetProperty("Arguments", out var argProp) && argProp.ValueKind == JsonValueKind.String ? argProp.GetString() : null;
            var principal = root.TryGetProperty("PrincipalUserId", out var prProp) && prProp.ValueKind == JsonValueKind.String ? prProp.GetString() : null;
            return new ScheduledTaskInspection(taskName, true, true, enabled, state, execPath, arguments, principal);
        }
        catch (JsonException ex)
        {
            return new ScheduledTaskInspection(taskName, false, false, false, null, null, null, null, ex.Message);
        }
    }

    internal static bool IsGuardianModulePath(string? modulePath, params string[] protectedRoots)
    {
        if (string.IsNullOrWhiteSpace(modulePath)
            || !string.Equals(Path.GetFileName(modulePath.Trim().Trim('"')), "NetGuardian.Guardian.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsPathUnderProtectedRoots(modulePath, protectedRoots);
    }

    public GuardianStatusReadResult ReadMachineGuardianStatus()
    {
        var path = Path.Combine(_machineDirectory, "guardian-status.json");
        try
        {
            var status = StateJson.DeserializeObject<GuardianStatus>(AtomicStateFile.Read(path));
            return status is not null
                ? new GuardianStatusReadResult(status, true, true)
                : new GuardianStatusReadResult(null, true, true, "guardian-status.json 内容无效");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new GuardianStatusReadResult(null, true, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new GuardianStatusReadResult(null, true, true, ex.Message);
        }
    }

    public ProcessVerificationState VerifyGuardianProcess(int processId, DateTimeOffset expectedStartedAt)
    {
        if (processId <= 0) return ProcessVerificationState.NotRunningOrMismatch;
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited) return ProcessVerificationState.NotRunningOrMismatch;

            if (!string.Equals(process.ProcessName, "NetGuardian.Guardian", StringComparison.OrdinalIgnoreCase))
            {
                return ProcessVerificationState.NotRunningOrMismatch;
            }

            try
            {
                var startUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
                if (Math.Abs((startUtc - expectedStartedAt.ToUniversalTime()).TotalSeconds) > 15)
                {
                    return ProcessVerificationState.NotRunningOrMismatch;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // 普通用户查询 SYSTEM 进程时无法读取 StartTime/MainModule，必须诚实返回 Inconclusive。
                return ProcessVerificationState.Inconclusive;
            }

            try
            {
                var modulePath = process.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(modulePath))
                {
                    return ProcessVerificationState.Inconclusive;
                }

                if (!IsGuardianModulePath(
                        modulePath,
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)))
                {
                    return ProcessVerificationState.NotRunningOrMismatch;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return ProcessVerificationState.Inconclusive;
            }

            return ProcessVerificationState.Verified;
        }
        catch (ArgumentException)
        {
            return ProcessVerificationState.NotRunningOrMismatch;
        }
        catch
        {
            return ProcessVerificationState.Inconclusive;
        }
    }

    public async Task<PowerPolicySnapshot> InspectPowerPolicyAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new PowerPolicySnapshot(false, null, false, null, false, null, null, "Windows only.");
        }

        var sleepResult = await _commands.RunAsync(
            "powercfg.exe",
            ["/query", "SCHEME_CURRENT", "SUB_SLEEP", "STANDBYIDLE"],
            cancellationToken).ConfigureAwait(false);
        var wifiPowerResult = await _commands.RunAsync(
            "powercfg.exe",
            ["/query", "SCHEME_CURRENT", "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1", "12bbebe6-58d6-4636-95bb-3217ef867c1a"],
            cancellationToken).ConfigureAwait(false);

        var acSleepSeconds = sleepResult.Ok ? ParsePowerCfgAcHexValue(sleepResult.Output) : null;
        var acWifiMode = wifiPowerResult.Ok ? ParsePowerCfgAcHexValue(wifiPowerResult.Output) : null;

        var activeWifi = FindPrimaryWirelessAdapter();
        var (nicOk, allowPowerOff, matchedName) = await QueryWirelessNicPowerOffAsync(activeWifi, cancellationToken).ConfigureAwait(false);

        string? error = null;
        if (!acSleepSeconds.HasValue && !acWifiMode.HasValue && !nicOk)
        {
            error = FirstErrorLine(sleepResult.Output);
        }

        return new PowerPolicySnapshot(
            AcSleepQuerySucceeded: acSleepSeconds.HasValue,
            AcSleepTimeoutSeconds: acSleepSeconds,
            WifiPowerQuerySucceeded: acWifiMode.HasValue,
            AcWifiPowerSavingMode: acWifiMode,
            NicPowerOffQuerySucceeded: nicOk,
            WifiAllowPowerOffToSavePower: allowPowerOff,
            MatchedWifiAdapter: matchedName,
            Error: error);
    }

    private static NetworkInterface? FindPrimaryWirelessAdapter()
    {
        try
        {
            var all = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                .ToArray();
            return all.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up) ?? all.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private async Task<(bool Ok, bool? AllowPowerOff, string? MatchedAdapter)> QueryWirelessNicPowerOffAsync(
        NetworkInterface? adapter,
        CancellationToken cancellationToken)
    {
        if (adapter is null) return (false, null, null);
        var guid = adapter.Id.Trim();
        if (!Regex.IsMatch(guid, @"^\{?[0-9a-fA-F-]{36}\}?$")) return (false, null, adapter.Name);
        if (!guid.StartsWith('{')) guid = "{" + guid + "}";

        var script = $$"""
            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
            $ErrorActionPreference='Stop'
            $base = 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}'
            $entry = Get-ChildItem $base -ErrorAction SilentlyContinue | ForEach-Object { Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue } | Where-Object {
                $_.NetCfgInstanceId -ieq '{{guid}}'
            } | Select-Object -First 1
            if ($null -ne $entry -and $null -ne $entry.PnPCapabilities) {
                [int]$entry.PnPCapabilities
            }
            """;

        var result = await _commands.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], cancellationToken).ConfigureAwait(false);
        if (result.Ok && int.TryParse(result.Output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pnpCaps))
        {
            return (true, (pnpCaps & 0x10) == 0, adapter.Name);
        }
        return (false, null, adapter.Name);
    }

    internal static int? ParsePowerCfgAcHexValue(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var match = PowerCfgAcLine.Match(output);
        if (!match.Success) return null;
        return int.TryParse(match.Groups["hex"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    public async Task<IReadOnlyList<WindowsServiceSnapshot>> InspectServicesAsync(
        IReadOnlyList<string> serviceNames,
        CancellationToken cancellationToken)
    {
        var validNames = serviceNames
            .Where(IsValidIdentifier)
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (validNames.Length == 0) return [];

        if (!OperatingSystem.IsWindows())
        {
            return validNames.Select(n => new WindowsServiceSnapshot(n, false, false, null, null, "Windows only.")).ToArray();
        }

        var script = BuildServiceQueryScript(validNames);
        var result = await _commands.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            var err = FirstErrorLine(result.Output);
            return validNames.Select(n => new WindowsServiceSnapshot(n, false, false, null, null, err)).ToArray();
        }

        return ParseServicesJson(validNames, result.Output);
    }

    internal static string BuildServiceQueryScript(IReadOnlyList<string> serviceNames)
    {
        var filterList = string.Join(",", serviceNames.Select(n => $"'{n}'"));
        var filterExpression = string.Join(" OR ", serviceNames.Select(name => $"Name='{name}'"));
        return $$"""
            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
            $ErrorActionPreference='Stop'
            $names = @({{filterList}})
            $filter = "{{filterExpression}}"
            $found = @{}
            Get-CimInstance Win32_Service -Filter $filter -Property Name,State,StartMode | ForEach-Object {
                $found[$_.Name.ToLowerInvariant()] = [pscustomobject]@{
                    ServiceName = $_.Name
                    Exists = $true
                    State = [string]$_.State
                    StartMode = [string]$_.StartMode
                }
            }
            $out = foreach ($n in $names) {
                $k = $n.ToLowerInvariant()
                if ($found.ContainsKey($k)) { $found[$k] }
                else { [pscustomobject]@{ ServiceName = $n; Exists = $false; State = $null; StartMode = $null } }
            }
            @($out) | ConvertTo-Json -Compress
            """;
    }

    internal static IReadOnlyList<WindowsServiceSnapshot> ParseServicesJson(IReadOnlyList<string> requestedNames, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return requestedNames.Select(n => new WindowsServiceSnapshot(n, false, false, null, null, "Empty output.")).ToArray();
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var list = new List<WindowsServiceSnapshot>();
            var elements = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : [doc.RootElement];
            foreach (var elem in elements)
            {
                var name = elem.TryGetProperty("ServiceName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                var exists = elem.TryGetProperty("Exists", out var ex) && ex.ValueKind == JsonValueKind.True;
                var state = elem.TryGetProperty("State", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                var startMode = elem.TryGetProperty("StartMode", out var sm) && sm.ValueKind == JsonValueKind.String ? sm.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    list.Add(new WindowsServiceSnapshot(name, true, exists, state, startMode));
                }
            }
            return list;
        }
        catch (JsonException ex)
        {
            return requestedNames.Select(n => new WindowsServiceSnapshot(n, false, false, null, null, ex.Message)).ToArray();
        }
    }

    public PendingRebootSnapshot InspectPendingReboot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new PendingRebootSnapshot(false, false, false, "Windows only.");
        }

        var wu = QueryRegistrySubKeyExists(
            HkeyLocalMachine,
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        var cbs = QueryRegistrySubKeyExists(
            HkeyLocalMachine,
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");

        if (!wu.QueryOk || !cbs.QueryOk)
        {
            var err = $"WU={wu.ErrorCode}, CBS={cbs.ErrorCode}";
            return new PendingRebootSnapshot(false, wu.Exists, cbs.Exists, err);
        }

        return new PendingRebootSnapshot(true, wu.Exists, cbs.Exists);
    }

    public async Task<RemoteAppCheckSnapshot> InspectRemoteAppAsync(WatchedRemoteAppConfig app, CancellationToken cancellationToken)
    {
        WindowsServiceSnapshot? svc = null;
        if (!string.IsNullOrWhiteSpace(app.ServiceName))
        {
            var services = await InspectServicesAsync([app.ServiceName], cancellationToken).ConfigureAwait(false);
            svc = services.FirstOrDefault();
        }

        var running = false;
        if (!string.IsNullOrWhiteSpace(app.ProcessName))
        {
            try
            {
                var procs = Process.GetProcessesByName(app.ProcessName);
                running = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
            }
            catch
            {
                running = false;
            }
        }

        var hasRunKey = false;
        if (OperatingSystem.IsWindows() && IsValidIdentifier(app.ProcessName))
        {
            var targetExe = app.ProcessName!.Trim();
            if (!targetExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) targetExe += ".exe";
            var runScript = $$"""
                [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
                $ErrorActionPreference='SilentlyContinue'
                $targetExe = '{{targetExe}}'
                $keys = @(
                    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run',
                    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
                )
                $matched = $false
                foreach ($k in $keys) {
                    $props = Get-ItemProperty $k
                    if ($props) {
                        foreach ($p in $props.PSObject.Properties) {
                            if ($p.Name -notlike 'PS*') {
                                $cmd = ([string]$p.Value).Trim()
                                $exe = if ($cmd.StartsWith('"')) { ($cmd.Substring(1) -split '"')[0] } else { ($cmd -split '\s+')[0] }
                                if ($exe -and [IO.Path]::GetFileName($exe) -ieq $targetExe) {
                                    $matched = $true
                                }
                            }
                        }
                    }
                }
                if ($matched) { 'true' } else { 'false' }
                """;
            var runResult = await _commands.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", runScript], cancellationToken).ConfigureAwait(false);
            hasRunKey = runResult.Ok && runResult.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        return new RemoteAppCheckSnapshot(app, svc, running, hasRunKey);
    }

    private static string FirstErrorLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Command failed.";
        var first = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Command failed.";
        return first.Length > 160 ? first[..160] + "..." : first;
    }

    private static readonly UIntPtr HkeyLocalMachine = new(0x80000002);
    private const int KeyRead = 0x20019;
    private const int KeyWow6464Key = 0x0100;
    private const int ErrorFileNotFound = 2;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(UIntPtr hKey, string lpSubKey, uint ulOptions, int samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    private static (bool QueryOk, bool Exists, int ErrorCode) QueryRegistrySubKeyExists(UIntPtr root, string subKey)
    {
        var status = RegOpenKeyExW(root, subKey, 0, KeyRead | KeyWow6464Key, out var handle);
        if (status == 0 && handle != IntPtr.Zero)
        {
            RegCloseKey(handle);
            return (true, true, 0);
        }
        if (status == ErrorFileNotFound)
        {
            return (true, false, ErrorFileNotFound);
        }
        return (false, false, status);
    }
}
