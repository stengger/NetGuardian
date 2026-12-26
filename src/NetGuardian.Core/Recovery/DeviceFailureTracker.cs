using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Recovery;

/// <summary>只有同一设备实例持续报告相同故障码，才可沿用此前的计时和恢复证据。</summary>
internal sealed record DeviceFaultIdentity(string InstanceId, int Code)
{
    public static DeviceFaultIdentity? From(WifiAdapterDiagnostics? d) =>
        d is { AdapterPresent: true, AdapterEnabled: not false, HardwareRadioOn: not false,
            ProblemCode: > 0 and not 22, DeviceInstanceId: { } id }
        && HighRiskRecoveryService.IsDeviceInstanceId(id) ? new(id, d.ProblemCode.Value) : null;

    public bool Matches(WifiAdapterDiagnostics? diagnostics) =>
        From(diagnostics) is { } other && Code == other.Code
            && string.Equals(InstanceId, other.InstanceId, StringComparison.OrdinalIgnoreCase);
}

public sealed class DeviceFailureTracker
{
    private readonly object _sync = new();
    private DeviceFaultIdentity? _fault;
    private DateTimeOffset _since;
    private DateTimeOffset _lastSeen;
    private int _completed;

    public DateTimeOffset? FailedSince { get { lock (_sync) return _fault is null ? null : _since; } }
    public bool RecoveryAttemptsCompleted { get { lock (_sync) return _completed == 3; } }
    internal DeviceFaultIdentity? Fault { get { lock (_sync) return _fault; } }
    internal bool IsRecent(DateTimeOffset now)
    {
        lock (_sync) return RecentObservation(now);
    }

    private bool RecentObservation(DateTimeOffset now) =>
        _fault is not null && now >= _lastSeen && now - _lastSeen <= TimeSpan.FromMinutes(3);

    public void Record(NetworkState state, DateTimeOffset now, WifiAdapterDiagnostics? diagnostics = null)
    {
        lock (_sync)
        {
            // 失败后每 10 秒复测，整轮上限两分钟。休眠、时钟跳变或较长的观测空白中断连续证据。
            if (state != NetworkState.AdapterFault || !RecentObservation(now) || !_fault!.Matches(diagnostics))
            {
                _fault = state == NetworkState.AdapterFault ? DeviceFaultIdentity.From(diagnostics) : null;
                _since = now;
                _completed = 0;
            }
            _lastSeen = now;
        }
    }

    private static int ActionBit(string action) => action switch { "WlanService" => 1, "Adapter" => 2, _ => 0 };

    internal void BeginAttempt(string action)
    {
        // 新一轮已准备发令，后续若失败或无法复测，不沿用本类动作更早的成功结果。
        lock (_sync) _completed &= ~ActionBit(action);
    }

    public void RecordRecoveryAttempt(string action)
    {
        lock (_sync)
            if (_fault is not null) _completed |= ActionBit(action);
    }

    internal void Clear()
    {
        lock (_sync)
        {
            _fault = null;
            _completed = 0;
        }
    }
}
