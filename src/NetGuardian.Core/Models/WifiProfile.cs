using System.Text.Json.Serialization;

namespace NetGuardian.Core.Models;

public sealed class WifiProfile
{
    public string Ssid { get; set; } = "";
    public string WindowsProfileName { get; set; } = "";

    [JsonIgnore]
    public string ConnectionProfileName => string.IsNullOrEmpty(WindowsProfileName) ? Ssid : WindowsProfileName;
    public int Priority { get; set; } = 100;
    public bool Enabled { get; set; } = true;
    public bool AutoConnect { get; set; } = true;

    // Windows 的当前模式仅作界面提示，不随旧配置写回系统。
    [JsonIgnore]
    public bool? WindowsAutoConnect { get; set; }

    [JsonIgnore]
    public bool HasModeConflict => WindowsAutoConnect is bool mode && mode != ParticipatesInRecovery;

    // 保留旧配置字段的含义，界面显式切换时同时更新两个字段。
    [JsonIgnore]
    public bool ParticipatesInRecovery
    {
        get => Enabled && AutoConnect;
        set
        {
            _previousMode = (Enabled, AutoConnect);
            Enabled = AutoConnect = value;
        }
    }

    private (bool Enabled, bool AutoConnect)? _previousMode;

    // 双向绑定先提交到源。恢复原值，等 Windows 和本地配置都写入成功再发布。
    public bool TakeRequestedMode()
    {
        var requested = ParticipatesInRecovery;
        if (_previousMode is { } previous) (Enabled, AutoConnect) = previous;
        _previousMode = null;
        return requested;
    }

    [JsonIgnore]
    public bool IsRecoveryCandidate => ParticipatesInRecovery && CredentialSaved;

    public int MinSignalPercent { get; set; }
    public bool CredentialSaved { get; set; }
    public string Security { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? LastFailureAt { get; set; }
    public int FailureCount { get; set; }
    public double? AverageLatencyMs { get; set; }
    public double? LastSpeedMbps { get; set; }
    public PortalAuthConfig? PortalAuth { get; set; }

    [JsonIgnore]
    public string DragHandle => "⋮⋮";

}
