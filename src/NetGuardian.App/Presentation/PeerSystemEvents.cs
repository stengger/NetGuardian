using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Linq;
using System.Security;
using System.Threading;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

internal enum PeerEventKind { UnexpectedRestart, BugCheck, Sleep, Wake, WifiDisconnect, AdapterReset, UnknownGap }
internal sealed record PeerEventHeader(DateTimeOffset At, string Provider, int Id);
internal sealed record PeerEvent(DateTimeOffset At, PeerEventKind Kind, DateTimeOffset? Until = null);
internal sealed record PeerEventWindow(PeerEvent[] Events, string[] Unavailable, bool Truncated);

// 仅查询固定通道的白名单事件。无需读取正文、事件参数、设备名、网络名或转储路径。
internal sealed class PeerSystemEvents(Func<string, DateTimeOffset, DateTimeOffset, IEnumerable<PeerEventHeader>> read)
{
    private const string Wlan = "Microsoft-Windows-WLAN-AutoConfig/Operational";
    private const int Maximum = 128;
    private static readonly Dictionary<(string Log, string Provider, int Id), PeerEventKind> Allowed = new()
    {
        [("System", "Microsoft-Windows-Kernel-Power", 41)] = PeerEventKind.UnexpectedRestart,
        [("System", "Microsoft-Windows-Kernel-Power", 42)] = PeerEventKind.Sleep,
        [("System", "Microsoft-Windows-Power-Troubleshooter", 1)] = PeerEventKind.Wake,
        [("System", "Microsoft-Windows-WER-SystemErrorReporting", 1001)] = PeerEventKind.BugCheck,
        [("System", "Microsoft-Windows-NDIS", 10400)] = PeerEventKind.AdapterReset,
        [(Wlan, "Microsoft-Windows-WLAN-AutoConfig", 8003)] = PeerEventKind.WifiDisconnect
    };

    public static PeerSystemEvents Windows { get; } = new(Headers);

    private static IEnumerable<PeerEventHeader> Headers(string log, DateTimeOffset start, DateTimeOffset end)
    {
        string Time(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
        var filters = Allowed.Keys.Where(k => k.Log == log)
            .Select(k => $"(Provider[@Name='{k.Provider}'] and EventID={k.Id})");
        var filter = $"*[System[TimeCreated[@SystemTime >= '{Time(start)}' and @SystemTime <= '{Time(end)}'] and ({string.Join(" or ", filters)})]]";
        using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, filter) { ReverseDirection = true });
        for (int i = 0; i <= Maximum; i++)
        {
            using var item = reader.ReadEvent(TimeSpan.FromSeconds(1));
            if (item == null) yield break;
            if (item.TimeCreated is { } at && item.ProviderName is { } provider)
                yield return new(new DateTimeOffset(at).ToUniversalTime(), provider, item.Id);
        }
    }

    public PeerEventWindow Query(DateTimeOffset start, DateTimeOffset end, CancellationToken token = default)
    {
        if (end < start || end - start > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(end));
        var unavailable = new List<string>();
        var events = new HashSet<PeerEvent>();
        bool truncated = false;
        foreach (var log in new[] { "System", Wlan })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                int count = 0;
                foreach (var e in read(log, start, end).Take(Maximum + 1))
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > Maximum) truncated = true;
                    if (e.At >= start && e.At <= end && Allowed.TryGetValue((log, e.Provider, e.Id), out var kind))
                        events.Add(new(e.At.ToUniversalTime(), kind));
                }
            }
            catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or SecurityException
                or InvalidOperationException or System.IO.IOException or PlatformNotSupportedException)
            {
                unavailable.Add(log == Wlan ? "WLAN" : "System");
            }
        }
        return new(events.OrderBy(e => e.At).TakeLast(Maximum).ToArray(), unavailable.ToArray(), truncated || events.Count > Maximum);
    }

    public static PeerEvent[] Gaps(JournalEntry[] rows) => rows.Zip(rows.Skip(1))
        .Where(p => p.First.Session == p.Second.Session && (p.Second.Sequence - p.First.Sequence != 1 ||
            (p.Second.Frame.Local.At - p.First.Frame.Local.At).TotalSeconds > 2.5))
        .Select(p => new PeerEvent(p.First.Frame.Local.At, PeerEventKind.UnknownGap, p.Second.Frame.Local.At)).ToArray();
}
