namespace NetGuardian.Core.PeerDiagnostics;

public enum OverlapKind { Unknown, Separate, Possible, Certain }

public sealed record WindowMatches(int Possible, int Certain, int LocalOnly, int WitnessOnly);

// 只有提供独立时间凭证的区间才能走这里。文件中的显示点没有探测边界，不能合成区间。
public static class WitnessAlignment
{
    public static OverlapKind Compare(SampleWindow a, SampleWindow b, long? radiusMs)
    {
        if (radiusMs is not long radius || radius < 0 || a.StartMs < 0 || b.StartMs < 0 ||
            a.EndMs <= a.StartMs || b.EndMs <= b.StartMs) return OverlapKind.Unknown;
        long margin = Math.Min(a.EndMs - b.StartMs, b.EndMs - a.StartMs);
        return margin > radius ? OverlapKind.Certain :
            margin <= -radius ? OverlapKind.Separate : OverlapKind.Possible;
    }

    public static WindowMatches? Match(IReadOnlyList<SampleWindow> local, IReadOnlyList<SampleWindow> reference,
        long offsetMs, long? radiusMs)
    {
        if (radiusMs is null or < 0 || offsetMs is < -86_400_000 or > 86_400_000 ||
            local.Count > 64 || reference.Count > 64) return null;
        static List<SampleWindow>? Project(IReadOnlyList<SampleWindow> rows, long offset)
        {
            var result = new List<SampleWindow>();
            foreach (var window in rows)
            {
                if (window.StartMs < 0 || window.EndMs <= window.StartMs || window.StartMs < offset ||
                    offset < 0 && window.EndMs > long.MaxValue + offset) return null;
                var next = new SampleWindow(window.StartMs - offset, window.EndMs - offset);
                if (result.Count != 0)
                {
                    if (next == result[^1]) continue;
                    if (next.StartMs < result[^1].EndMs) return null;
                }
                result.Add(next);
            }
            return result;
        }
        // 对端减本机为正时，对端时间更晚。仅投影至同一时间轴，不调整系统时钟。
        var a = Project(local, 0);
        var b = Project(reference, offsetMs);
        if (a == null || b == null) return null;
        int i = 0, j = 0, certain = 0, possible = 0;
        while (i < a.Count && j < b.Count)
        {
            var kind = Compare(a[i], b[j], radiusMs);
            if (kind == OverlapKind.Separate)
            {
                if (a[i].EndMs <= b[j].StartMs) i++;
                else j++;
                continue;
            }
            if (kind == OverlapKind.Certain) certain++;
            else possible++;
            i++;
            j++;
        }
        return new(possible, certain, a.Count - possible - certain, b.Count - possible - certain);
    }
}
