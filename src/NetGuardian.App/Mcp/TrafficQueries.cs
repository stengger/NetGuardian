using System;
using System.Linq;
using System.Threading;
using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Mcp;

internal static class TrafficQueries
{
    internal static McpReply Read(McpCall call, DiagnosticJournal journal, TrafficJournal details,
        TrafficMinuteStore minutes, CancellationToken token)
    {
        if (!call.ReadOnly || call.Name != "rank_traffic") return McpReply.Fail("unknown_tool");
        token.ThrowIfCancellationRequested();
        var duration = call.Number("seconds");
        var offset = call.Number("startSeconds");
        var ago = call.Number("endSecondsAgo");
        bool scoped = call.Arguments.TryGetProperty("id", out var id);
        if (duration < 1 || offset < 0 || ago < 0 || (scoped
            ? call.Arguments.TryGetProperty("endSecondsAgo",out _) || duration > 3600 || (long)duration + offset > int.MaxValue
            : call.Arguments.TryGetProperty("startSeconds",out _) || (long)duration + ago > 604800))
            return McpReply.Fail("invalid_range");

        bool peakOnly = call.Arguments.TryGetProperty("atUploadPeak",out var flag) && flag.GetBoolean();
        if (peakOnly && !scoped) return McpReply.Fail("session_required");
        TrafficPeak? peak = null;
        DateTimeOffset from;
        TrafficSnapshot seconds;
        TrafficHistory history;
        if (scoped)
        {
            if (!Guid.TryParseExact(id.GetString(),"N",out var key)) return McpReply.Fail("session_unavailable");
            var session = JournalSession.From(journal.Snapshot()).FirstOrDefault(s => s.Id == key);
            if (session == null) return McpReply.Fail("session_unavailable");
            from = DateTimeOffset.FromUnixTimeSeconds(session.Started.ToUnixTimeSeconds()).AddSeconds(offset);
            // 分钟汇总不含会话号，不能拿来补指定会话的逐秒空白。
            if (peakOnly)
            {
                peak = TrafficPeak.Find(session.Rows,from,from.AddSeconds(duration));
                if (peak == null) return McpReply.Fail("peak_unavailable");
                from = peak.Second;
                duration = 1;
            }
            seconds = details.Read(key);
            history = new([],false);
        }
        else
        {
            from = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddSeconds(-ago-duration);
            seconds = details.Read();
            token.ThrowIfCancellationRequested();
            history = minutes.Read();
        }
        token.ThrowIfCancellationRequested();
        var until = from.AddSeconds(duration);
        var rank = seconds.Rank(history.Minutes,from,until);
        object Describe(AppTotal a)
        {
            string capture = a.Capture.ToString("N");
            if (rank.Detail(a) is not { } d)
                return new { capture, app = a.App, sent = a.Sent, received = a.Received };
            long[] Pair(Func<TrafficPath,bool> match) => [d.Sent(match),d.Received(match)];
            var b = d.Protocols;
            return new { capture, app = a.App, sent = a.Sent, received = a.Received, detail = new
            {
                tcp = new[] { b.TcpUp,b.TcpDown }, udp = new[] { b.UdpUp,b.UdpDown },
                unclassified = new[] { d.UnclassifiedSent,d.UnclassifiedReceived },
                loopback = Pair(x => x.Scope == TrafficScope.Loopback),
                sameHost = Pair(x => x.Scope == TrafficScope.SameHost),
                onLink = Pair(x => x.Scope == TrafficScope.OnLink),
                offLink = Pair(x => x.Scope == TrafficScope.OffLink),
                unknown = Pair(x => x.Scope == TrafficScope.Unknown),
                proxy = Pair(x => x.Proxy),
                binding = new { physical = Pair(x => x.Interface == TrafficInterface.Physical),
                    tunnelOrVirtual = Pair(x => x.Interface == TrafficInterface.VirtualOrTunnel),
                    other = Pair(x => x.Interface == TrafficInterface.Other),
                    unknown = Pair(x => x.Interface == TrafficInterface.Unknown) }
            } };
        }
        var up = rank.Upload.Take(20).Select(Describe).ToArray();
        var down = rank.Download.Take(20).Select(Describe).ToArray();
        object Result(int take) => new
        {
            startUtc = from, endExclusiveUtc = until, coveredSeconds = rank.CoveredSeconds,
            complete = rank.Complete, boundaryExcluded = rank.BoundaryExcluded, firstUtc = rank.First,
            throughExclusiveUtc = rank.Through, damaged = seconds.Damaged, lost = seconds.Lost,
            limited = seconds.Limited || history.Limited, truncated = rank.Upload.Length > take,
            peak, detailedSeconds = rank.DetailedSeconds, classifiedSeconds = rank.ClassifiedSeconds,
            physical = rank.Physical, physicalWindows = rank.PhysicalWindows,
            upload = up.Take(take), download = down.Take(take),
            secondsMeasured = !scoped || duration > 60 ? null : seconds.Rows
                .Where(r => r.At >= from && r.At.AddSeconds(1) <= until)
                .Select(r => new { atUtc = r.At, sent = r.Totals.Sum(t => t.TcpUp + t.UdpUp),
                    received = r.Totals.Sum(t => t.TcpDown + t.UdpDown) }).ToArray(),
            limits = "进程收发含回环和可能的代理转发，同一数据可能重复计数。明细数组依次为发送、接收字节。协议只含实测明细，unclassified 为缺少路径分类的原始量。proxy 与绑定是附加线索，不累加。物理网卡窗口独立，缺测不能填零。编号仅单次有效，0 为未归属。不能推断串流或卡顿原因。"
        };
        for (int take = 20; take >= 1; take /= 2)
        {
            token.ThrowIfCancellationRequested();
            var result = Result(take);
            if (JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Serialize(result)).Length <= 44 * 1024)
                return new(result);
        }
        return McpReply.Fail("traffic_too_large");
    }
}
