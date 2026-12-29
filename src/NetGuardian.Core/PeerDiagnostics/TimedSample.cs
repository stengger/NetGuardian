using System.Text.Json.Serialization;

namespace NetGuardian.Core.PeerDiagnostics;

public enum ProbeOutcome { Unknown, Reply, TimedOut, Unreachable, OtherStatus, Failed, NotSent }

public sealed record TimedProbe(SampleWindow? Window, ProbeOutcome Outcome, int? RttMs)
{
    public static TimedProbe Unknown { get; } = new(null, ProbeOutcome.Unknown, null);

    [JsonIgnore]
    public int? Legacy => Outcome switch
    {
        ProbeOutcome.Reply => RttMs,
        ProbeOutcome.TimedOut or ProbeOutcome.Unreachable or ProbeOutcome.OtherStatus => -1,
        _ => null
    };
}

// AnchorMs 与 Reading.At 是同一次采样开始时的两个时钟读数。
public sealed record TimedSample(Reading Reading, SampleWindow? Traffic,
    TimedProbe Gateway, TimedProbe PublicA, TimedProbe PublicB, long? AnchorMs = null)
{
    public SpeedExposure? SpeedTest { get; init; }
    public ProtocolInterval? Protocol { get; init; }
    public ProbeTraffic? ProbeTraffic { get; init; }
    public WifiObservation? Wifi { get; init; }
    public AppPerformance? Performance { get; init; }
    public static TimedSample Untimed(Reading reading) =>
        new(reading, null, TimedProbe.Unknown, TimedProbe.Unknown, TimedProbe.Unknown);
}
