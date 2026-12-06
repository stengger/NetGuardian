namespace NetGuardian.Core.Optimization;

public static class OptimizationComparisonCalculator
{
    public static OptimizationComparison Compare(OptimizationSnapshot baseline, OptimizationSnapshot current) => new(baseline, current,
    [
        Delta(OptimizationMetric.GatewayAvgMs, baseline.GatewayAvgMs, current.GatewayAvgMs),
        Delta(OptimizationMetric.GatewayMaxMs, baseline.GatewayMaxMs, current.GatewayMaxMs),
        Delta(OptimizationMetric.GatewayStdDevMs, baseline.GatewayStdDevMs, current.GatewayStdDevMs),
        Delta(OptimizationMetric.PacketLossPercent, baseline.PacketLossPercent, current.PacketLossPercent),
        Delta(OptimizationMetric.RssiDbm, baseline.RssiDbm, current.RssiDbm),
        Delta(OptimizationMetric.ReceiveRateMbps, baseline.ReceiveRateMbps, current.ReceiveRateMbps),
        Delta(OptimizationMetric.TransmitRateMbps, baseline.TransmitRateMbps, current.TransmitRateMbps),
        Delta(OptimizationMetric.StrongInterfererCount, baseline.StrongInterfererCount, current.StrongInterfererCount)
    ]);

    private static MetricDelta Delta(OptimizationMetric metric, double? before, double? after)
    {
        var change = after - before;
        // 负数基线用绝对值作为分母，让变化百分比保留变化量的方向。
        double? percent = before is double baseline && baseline != 0 ? change / Math.Abs(baseline) * 100 : null;
        return new(metric, before, after, change, percent);
    }
}
