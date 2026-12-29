using System;
using System.Linq;
using System.Threading;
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
        static object[] Top(AppTotal[] items) => items.Take(20).Select(a => (object)new
        {
            capture = a.Capture.ToString("N"), app = a.App, sent = a.Sent, received = a.Received
        }).ToArray();
        return new(new
        {
            startUtc = from, endExclusiveUtc = until, coveredSeconds = rank.CoveredSeconds,
            complete = rank.Complete, boundaryExcluded = rank.BoundaryExcluded, firstUtc = rank.First,
            throughExclusiveUtc = rank.Through, damaged = seconds.Damaged, lost = seconds.Lost,
            limited = seconds.Limited || history.Limited, truncated = rank.Upload.Length > 20,
            upload = Top(rank.Upload), download = Top(rank.Download),
            secondsMeasured = !scoped || duration > 60 ? null : seconds.Rows
                .Where(r => r.At >= from && r.At.AddSeconds(1) <= until)
                .Select(r => new { atUtc = r.At, sent = r.Totals.Sum(t => t.TcpUp + t.UdpUp),
                    received = r.Totals.Sum(t => t.TcpDown + t.UdpDown) }).ToArray(),
            limits = "Windows 整机 TCP/UDP 收发字节，含回环和可能的代理转发。编号只在单次采集内有效，0 为未归属。缺测不能填零。不能当作物理出口、远控流量或卡顿原因。"
        });
    }
}
