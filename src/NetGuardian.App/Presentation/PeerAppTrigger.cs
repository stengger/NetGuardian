using System;
using System.Collections.Generic;
using System.Linq;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

internal enum SamplingOwner { None, Manual, Paired, Mcp, Application }
internal enum TriggerDecision { None, Start, Stop }

// 调用者只传入用户选中的应用、具有可见窗口且已核实创建时间的实例。
internal sealed class PeerAppTrigger
{
    private readonly HashSet<AppInstance> _suppressed = [];
    private int _duration;
    private long? _start;
    private AppInstance? _owner;
    public AppInstance? Target => _owner;

    public void Enable(int seconds)
    {
        if (seconds is < 15 or > 3600) throw new ArgumentOutOfRangeException(nameof(seconds));
        _duration = seconds * 1000;
        _suppressed.Clear();
        _start = null;
        _owner = null;
    }

    public void ManualStop(IEnumerable<AppInstance> active)
    {
        _suppressed.UnionWith(active);
        if (_owner is { } app) _suppressed.Add(app);
        _owner = null;
        _start = null;
    }

    public TriggerDecision Disable(SamplingOwner current)
    {
        _duration = 0;
        _start = null;
        _owner = null;
        _suppressed.Clear();
        return current == SamplingOwner.Application ? TriggerDecision.Stop : TriggerDecision.None;
    }

    public bool Expired(long now) =>
        _start is { } started && (now < started || now - started >= _duration);

    public TriggerDecision Check(IReadOnlyCollection<AppInstance> active, long now, SamplingOwner current)
    {
        if (_duration == 0) return TriggerDecision.None;
        if (current is not (SamplingOwner.Application or SamplingOwner.None))
        {
            ManualStop(active);
            return TriggerDecision.None;
        }
        if (current == SamplingOwner.Application)
        {
            if (_owner is { } key && active.Contains(key) && _start.HasValue && !Expired(now)) return TriggerDecision.None;
            ManualStop(active);
            return TriggerDecision.Stop;
        }
        if (_suppressed.Count >= 4096) return Disable(current);
        var match = active.FirstOrDefault(item => item.Pid > 0 && item.CreatedUtcTicks > 0 && !_suppressed.Contains(item));
        if (match == default) return TriggerDecision.None;
        _owner = match;
        _start = now;
        return TriggerDecision.Start;
    }
}
