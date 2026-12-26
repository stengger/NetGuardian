using System.Text;
using System.Text.Json;
using NetGuardian.Core.SystemCommands;

namespace NetGuardian.Core.Recovery;

/// <summary>
/// Executes the two high-risk recovery actions. Only ever invoked by the engine
/// after <see cref="Monitoring.RecoveryPlanner.EvaluateHighRisk"/> returned Proceed.
/// </summary>
public interface IHighRiskRecoveryService
{
    Task<SystemCommandResult> RestartWlanServiceAsync(CancellationToken cancellationToken = default);
    Task<SystemCommandResult> RestartAdapterAsync(string adapterName, CancellationToken cancellationToken = default);

    // 预算层把预留前的记录交给最终复核，避免等待期间调长冷却却仍按旧值发令。
    async Task<SystemCommandResult> RestartVerifiedAsync(string action, string? target, TimeSpan minimumCooldown,
        Func<CancellationToken, DateTimeOffset?, Task> verify, CancellationToken cancellationToken, Action? dispatched = null)
    {
        await verify(cancellationToken, null);
        cancellationToken.ThrowIfCancellationRequested();
        var operation = action switch
        {
            "Adapter" when !string.IsNullOrWhiteSpace(target) => RestartAdapterAsync(target, cancellationToken),
            "WlanService" => RestartWlanServiceAsync(cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        // 已交给执行器即为尝试。任务随后可能因中途取消、超时或异常而没有命令返回值。
        SystemCommandResult result;
        try { dispatched?.Invoke(); }
        finally
        {
            // 观察者异常也不能提前释放监控锁，把尚未重启的服务或网卡留给下一轮。
            result = await operation;
        }
        return result;
    }
}

public sealed class HighRiskRecoveryService : IHighRiskRecoveryService
{
    private readonly ISystemCommandRunner _commands;

    public HighRiskRecoveryService(ISystemCommandRunner commands)
    {
        _commands = commands;
    }

    public async Task<SystemCommandResult> RestartWlanServiceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SystemCommandResult stop;
        SystemCommandResult start;
        try { stop = await _commands.RunAsync("net.exe", ["stop", "WlanSvc"], cancellationToken); }
        finally
        {
            // 停止已发出后，无论取消还是异常，都使用独立期限恢复服务。
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            start = await _commands.RunAsync("net.exe", ["start", "WlanSvc"], cleanup.Token);
        }
        var output = string.Join(Environment.NewLine, new[] { stop.Output, start.Output }.Where(text => !string.IsNullOrWhiteSpace(text)));
        // 只有系统明确报告服务原本未运行时，启动成功才足以确认恢复。
        var alreadyStopped = !stop.Ok && System.Text.RegularExpressions.Regex.IsMatch(stop.Output, @"(?i)NET HELPMSG\s+3521\b");
        return new SystemCommandResult(!start.Ok || stop.Ok || alreadyStopped ? start.ExitCode : stop.ExitCode,
            $"停止={stop.ExitCode}，启动={start.ExitCode}。{output}");
    }

    public async Task<SystemCommandResult> RestartAdapterAsync(string adapterName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 设备实例 ID 的枚举前缀不只包含 PCI 和 USB。只要参数带有实例 ID 的反斜杠，
        // 就交给 pnputil，普通网络接口名称仍走 netsh 的禁用/启用流程。
        if (IsDeviceInstanceId(adapterName))
            return await _commands.RunAsync("pnputil.exe", ["/restart-device", adapterName], cancellationToken);
        SystemCommandResult disable;
        SystemCommandResult enable;
        try
        {
            disable = await _commands.RunAsync("netsh.exe",
                ["interface", "set", "interface", $"name={adapterName}", "admin=disabled"], cancellationToken);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            enable = await _commands.RunAsync("netsh.exe",
                ["interface", "set", "interface", $"name={adapterName}", "admin=enabled"], cleanup.Token);
        }
        var output = string.Join(Environment.NewLine, new[] { disable.Output, enable.Output }.Where(text => !string.IsNullOrWhiteSpace(text)));
        return new SystemCommandResult(!enable.Ok || disable.Ok ? enable.ExitCode : disable.ExitCode,
            $"禁用={disable.ExitCode}，启用={enable.ExitCode}。{output}");
    }

    internal static bool IsDeviceInstanceId(string value) =>
        value.Contains('\\') && value.IndexOf('\\') > 0;
}

public sealed record HighRiskAlert(
    DateTimeOffset Timestamp,
    string Action,
    bool? CommandOk,
    bool? NetworkOkAfter,
    string? StateBefore,
    string? StateAfter);

/// <summary>
/// Writes the "last high-risk action" alert file that remote operators can poll:
/// %APPDATA%\NetGuardian\alerts\last-high-risk.json
/// </summary>
public static class HighRiskAlertWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultDirectory
    {
        get
        {
            return Path.Combine(NetGuardian.Core.Runtime.GuardianPaths.DefaultDirectory, "alerts");
        }
    }

    public static void Write(HighRiskAlert alert, string? directory = null)
    {
        try
        {
            var target = directory ?? DefaultDirectory;
            Directory.CreateDirectory(target);
            File.WriteAllText(
                Path.Combine(target, "last-high-risk.json"),
                JsonSerializer.Serialize(alert, JsonOptions),
                Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Alerting must never break recovery.
        }
    }
}
