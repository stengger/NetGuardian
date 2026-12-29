namespace NetGuardian.Core.PeerDiagnostics;

public readonly record struct AppInstance(int Pid, long CreatedUtcTicks);

public enum PerformanceState { Unknown, Running, Exited, Denied, Stale, Unavailable }

// 只进入本机时序，既不暴露进程号，也不把最忙引擎的利用率当成整卡负载。
public sealed record AppPerformance(PerformanceState State, AppState Window, double? Cpu, long? WorkingSetBytes,
    double? Peak, double? Encode, double? Decode, long AgeMs)
{
    // 某些驱动只提供合并的 VideoCodec 利用率，不能据此区分编码和解码。
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? Codec { get; init; }

    private static bool Percent(double? n) => n is null or >= 0 and <= 100;
    internal bool Valid => Enum.IsDefined(State) && Enum.IsDefined(Window) && AgeMs >= 0 &&
        Percent(Cpu) && Percent(Peak) && Percent(Encode) && Percent(Decode) && Percent(Codec) &&
        (Codec is null || Peak >= Codec) && WorkingSetBytes is not < 0 &&
        (State == PerformanceState.Running ? AgeMs <= 6000 :
            Cpu == null && Peak == null && Encode == null && Decode == null && WorkingSetBytes == null);
    public static AppPerformance Missing(PerformanceState state, long age = 0, AppState window = AppState.Unknown) =>
        new(state, window, null, null, null, null, null, age);
}
