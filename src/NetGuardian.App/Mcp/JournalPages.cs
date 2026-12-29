using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Mcp;

// 每条管道独享，按请求顺序访问。只缓存分页边界，过期数据不能靠旧游标取回。
internal sealed class JournalPages
{
    private sealed record Query(Guid Id, int Start, int Duration);
    private sealed record Cursor(int After, int Through, int First, DateTimeOffset Started,
        DateTimeOffset Issued, int Count);
    private readonly Dictionary<Query, Cursor> _queries = new();
    private (Guid Id, int First, int Last)[]? _sessions;
    private int _offset;
    private DateTimeOffset _listed;
    private ((Guid Id,bool Pinned)[] Ids, int Offset, DateTimeOffset At)? _experiments;

    public McpReply Experiments(int offset, ExperimentSummary[] rows, Func<ExperimentSummary,object> describe,
        CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var ids = rows.Select(r => (r.Id,r.Pinned)).ToArray();
        if (offset != 0 && (_experiments is not { } prior || prior.Offset != offset ||
            now < prior.At || now - prior.At > TimeSpan.FromMinutes(5) || !ids.SequenceEqual(prior.Ids)))
            return Expired();
        var started = offset == 0 ? now : _experiments!.Value.At;
        _experiments = null;
        var items = new List<object>();
        int bytes = 0;
        foreach (var row in rows.Skip(offset))
        {
            token.ThrowIfCancellationRequested();
            var item = describe(row);
            bytes += JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Serialize(item)).Length + 1;
            if (bytes > 44 * 1024)
            {
                if (items.Count == 0) return McpReply.Fail("summary_too_large");
                _experiments = (ids, offset + items.Count, started);
                break;
            }
            items.Add(item);
        }
        return new(new { items, nextOffset = _experiments?.Offset, total = ids.Length });
    }

    private static McpReply Expired() => McpReply.Fail("snapshot_expired");

    public McpReply Read(McpCall call, DiagnosticJournal journal, Guid? active, CancellationToken token,
        PeerSystemEvents? system = null)
    {
        token.ThrowIfCancellationRequested();
        var snapshot = journal.Snapshot();
        token.ThrowIfCancellationRequested();
        var sessions = JournalSession.From(snapshot);
        var now = DateTimeOffset.UtcNow;
        if (call.Name == "list_sessions")
        {
            var offset = call.Number("offset");
            if (offset == 0)
            {
                _sessions = sessions.Select(s => (s.Id, s.First.Sequence, s.Last.Sequence)).ToArray();
                _listed = now;
            }
            else if (_sessions == null || offset != _offset || offset >= _sessions.Length ||
                     now < _listed || now - _listed > TimeSpan.FromMinutes(5)) return Expired();
            var byId = sessions.ToDictionary(s => s.Id);
            var page = new List<object>();
            foreach (var (id, first, last) in _sessions.Skip(offset).Take(30))
            {
                if (!byId.TryGetValue(id, out var session) || first != session.First.Sequence) return Expired();
                var rows = session.Rows.TakeWhile(r => r.Sequence <= last).ToArray();
                if (rows.Length == 0 || rows[^1].Sequence != last) return Expired();
                var frozen = session with { Rows = rows };
                page.Add(new
                {
                    id = id.ToString("N"), startedUtc = session.Started.ToUniversalTime(),
                    firstUtc = frozen.First.Frame.Local.At.ToUniversalTime(), lastUtc = frozen.Last.Frame.Local.At.ToUniversalTime(),
                    firstSequence = first, throughSequence = last, count = rows.Length, gaps = frozen.Gaps,
                    startMissing = first > 1, state = active == id ? "sampling" : session.Closed ? "stopped" : "end_unknown",
                    peerReadings = rows.Select(r => r.Frame.Direct?.Peer?.At).OfType<DateTimeOffset>().Distinct().Count(),
                    trafficWindows = rows.Count(r => r.Traffic != null), timedProbes = rows.Count(r => r.AnchorMs != null),
                    selectedAppSamples = rows.Count(r => r.Performance?.State == PerformanceState.Running),
                    protocolIntervals = rows.Count(r => r.Protocol != null),
                    speedTestSamples = rows.Count(r => r.SpeedTest != null), cpuSamples = rows.Count(r => r.Frame.Local.Cpu != null)
                });
            }
            _offset = offset + page.Count;
            return new(new { sessions = page, nextOffset = _offset < _sessions.Length ? (int?)_offset : null,
                damaged = snapshot.Damaged, capacityLimited = snapshot.Limited });
        }

        var key = new Query(Guid.ParseExact(call.Arguments.GetProperty("id").GetString()!, "N"),
            call.Number("startSeconds"), call.Number("seconds"));
        if ((long)key.Start + key.Duration > int.MaxValue) return McpReply.Fail("invalid_range");
        var after = call.Number("afterSequence");
        var target = sessions.FirstOrDefault(s => s.Id == key.Id);
        if (target == null) return after == 0 ? McpReply.Fail("session_unavailable") : Expired();
        var from = target.Started.AddSeconds(key.Start).ToUniversalTime();
        var until = from.AddSeconds(key.Duration);
        if (call.Name == "read_system_events")
        {
            if (system == null) return McpReply.Fail("events_unavailable");
            var limit = sessions.Select(s => s.First.Frame.Local.At).Where(t => t > target.Last.Frame.Local.At)
                .DefaultIfEmpty(now).Min();
            var lower = from < target.First.Frame.Local.At ? target.First.Frame.Local.At : from;
            var upper = until < limit ? until : limit;
            if (upper <= lower) return McpReply.Fail("outside_buffer");
            var result = system.Query(lower, upper, token);
            var events = result.Events.Concat(PeerSystemEvents.Gaps(target.Rows))
                .Where(e => e.At >= lower && e.At < upper).OrderBy(e => e.At).ToArray();
            return new(new
            {
                startUtc = lower.ToUniversalTime(), endExclusiveUtc = upper.ToUniversalTime(),
                unavailable = result.Unavailable, truncated = result.Truncated || events.Length > 128,
                events = events.TakeLast(128).Select(e => new { at = e.At, until = e.Until, kind = e.Kind.ToString(),
                    source = e.Kind == PeerEventKind.UnknownGap ? "sampling" : "system_log" })
            });
        }
        int through = target.Last.Sequence;
        var issued = now;
        Cursor? prior = null;
        if (after != 0)
        {
            if (!_queries.TryGetValue(key, out prior) || prior.After != after || prior.Started != target.Started ||
                target.First.Sequence > prior.First || target.Last.Sequence < prior.Through ||
                now < prior.Issued || now - prior.Issued > TimeSpan.FromMinutes(5)) return Expired();
            through = prior.Through;
            issued = prior.Issued;
        }
        var window = target.Rows.Where(r => r.Sequence <= through && r.Frame.Local.At >= from && r.Frame.Local.At < until).ToArray();
        if (prior != null && (window.Length != prior.Count || !window.Any(r => r.Sequence == after))) return Expired();
        if (window.Length == 0) return McpReply.Fail("no_samples");
        var pageRows = new List<object>();
        var bytes = 0;
        int? next = null;
        var seen = new HashSet<DateTimeOffset>();
        JournalEntry? previous = null;
        foreach (var row in window)
        {
            token.ThrowIfCancellationRequested();
            var firstPeer = row.Frame.Direct?.Peer is { } peer && seen.Add(peer.At);
            if (row.Sequence > after)
            {
                var data = Describe(row, previous, firstPeer);
                // 线上结果是嵌套 JSON 字符串，按实际二次转义后的 UTF-8 字节数预留响应头。
                bytes += JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Serialize(data)).Length + 1;
                if (pageRows.Count == 60 || bytes > 44 * 1024)
                {
                    if (pageRows.Count == 0) return McpReply.Fail("sample_too_large");
                    next = previous!.Sequence;
                    break;
                }
                pageRows.Add(data);
            }
            previous = row;
        }
        _queries.Remove(key);
        if (next is { } cursor)
        {
            if (_queries.Count >= 8) _queries.Remove(_queries.MinBy(p => p.Value.Issued).Key);
            _queries[key] = new(cursor, through, window[0].Sequence, target.Started, issued, window.Length);
        }
        return new(new
        {
            id = target.Id.ToString("N"), startUtc = from, endExclusiveUtc = until,
            firstUtc = window[0].Frame.Local.At.ToUniversalTime(), lastUtc = window[^1].Frame.Local.At.ToUniversalTime(),
            throughSequence = through, samples = pageRows, nextAfterSequence = next, damaged = snapshot.Damaged,
            capacityLimited = snapshot.Limited, limits = PeerReport.Limits
        });
    }

    private static object Describe(JournalEntry row, JournalEntry? previous, bool firstPeer)
    {
        static object Protocol(ProtocolCounters c) => new
        {
            tcpSent = c.TcpSent, tcpResent = c.TcpResent, udpSent = c.UdpSent, udpReceiveErrors = c.UdpReceiveErrors
        };
        static object Probe(TimedProbe probe) => new
        {
            outcome = probe.Outcome.ToString(), startMs = probe.Window?.StartMs,
            endMs = probe.Window?.EndMs, rttMs = probe.RttMs
        };
        bool? Overlap(TimedProbe? probe) => previous == null || row.Sequence - previous.Sequence != 1 ? null :
            SampleWindow.Matches(row.Session, row.Frame.Local.Route, row.Traffic,
                previous.Session, previous.Frame.Local.Route, probe?.Window);
        return new
        {
            sequence = row.Sequence, frame = PeerReport.Describe(row.Frame), uniquePeerInWindow = firstPeer,
            gapBefore = previous == null ? (bool?)null : row.Sequence - previous.Sequence != 1 ||
                (row.Frame.Local.At - previous.Frame.Local.At).TotalSeconds > 2.5,
            speedTest = row.SpeedTest is { } load ? new { startUtc = load.StartUtc, endUtc = load.EndUtc } : null,
            selectedApp = row.Performance is { } app ? new
            {
                state = app.State.ToString(), window = app.Window.ToString(), ageMs = app.AgeMs,
                cpuPercentOfMachine = app.Cpu, workingSetBytes = app.WorkingSetBytes,
                gpuPeakEnginePercent = app.Peak, gpuEncodePercent = app.Encode, gpuDecodePercent = app.Decode,
                gpuCombinedVideoCodecPercent = app.Codec
            } : null,
            systemProtocol = row.Protocol is { } counters ? new
            {
                startMs = counters.Window.StartMs, endMs = counters.Window.EndMs,
                elapsedMs = counters.Window.EndMs - counters.Window.StartMs,
                ipv4 = Protocol(counters.IPv4), ipv6 = Protocol(counters.IPv6)
            } : null,
            wifi = row.Wifi is { } wifi && row.AnchorMs is { } anchor ? new
            {
                observedMs = wifi.ObservedMs, ageMs = wifi.AgeMs(anchor), cached = wifi.ObservedMs < anchor,
                negotiatedReceiveMbps = wifi.ReceiveMbps, negotiatedTransmitMbps = wifi.TransmitMbps,
                band = wifi.Band.ToString(), channel = wifi.Channel, accessPointChanged = wifi.AccessPointChanged
            } : null,
            probeTraffic = row.ProbeTraffic is { } wait ? new
            {
                startMs = wait.Window.StartMs, endMs = wait.Window.EndMs, sentBytes = wait.SentBytes,
                comparable = wait.Comparable(row.PublicA,row.PublicB,row.Gateway) && row.SpeedTest == null
            } : null,
            peerObservation = row.Observation,
            anchorMs = row.AnchorMs, trafficStartMs = row.Traffic?.StartMs, trafficEndMs = row.Traffic?.EndMs,
            gateway = Probe(row.Gateway), publicA = Probe(row.PublicA), publicB = Probe(row.PublicB),
            trafficOverlapsPreviousProbe = new { gateway = Overlap(previous?.Gateway),
                publicA = Overlap(previous?.PublicA), publicB = Overlap(previous?.PublicB) }
        };
    }
}
