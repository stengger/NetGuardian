using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Logging;

/// <summary>增量读取各目录的月日志。仅消费完整行，按事件标识去重，旧日志原地只读。</summary>
public sealed class IncidentHistoryReader(IEnumerable<string> directories)
{
    private readonly MonthlyJournalDirectoryReader<IncidentStep> _reader = new(directories, ParseStep);
    private IReadOnlyList<IncidentSummary> _history = [];
    public IReadOnlyList<string> Errors => _reader.Errors;

    public IReadOnlyList<IncidentSummary> Read()
    {
        if (_reader.TryReadUpdated(out var steps))
            _history = Build(steps);
        return _history;
    }

    private static IncidentStep? ParseStep(string path, long lineNumber, string line)
    {
        var r = JsonSerializer.Deserialize<JournalRecord>(line);
        if (r?.Timestamp is null || r.Timestamp == default) return null;
        if (r.Schema == 2 && r.Type == "incident" && r.Incident is { } step &&
            !string.IsNullOrWhiteSpace(step.Id) && !string.IsNullOrWhiteSpace(step.Session) && step.At == r.Timestamp)
        {
            return step with { RawLog = line };
        }
        if (r.Schema is null && (r.Type == "check" && r.Ok.HasValue || r.Type == "recovery" && r.Action == "connected"))
        {
            var key = $"{Path.GetFileName(path)}|{lineNumber}|{line}";
            var id = "v1-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            return new(id, r.Timestamp, r.Ok == false ? IncidentStepKind.Failure : IncidentStepKind.LegacyRestored,
                "旧版日志", "v1", r.Ssid, r.State) { RawLog = line };
        }
        return null;
    }

    private static IReadOnlyList<IncidentSummary> Build(IEnumerable<IncidentStep> source)
    {
        var result = new List<IncidentSummary>();
        var steps = new List<IncidentStep>();
        var duration = TimeSpan.Zero;
        bool gap = false, attempted = false;
        void Finish(IncidentOutcome outcome)
        {
            var first = steps[0];
            result.Add(new(first.Id, first.At, outcome == IncidentOutcome.Open ? null : steps[^1].At,
                first.Target, outcome, duration, gap, first.Session == "v1", steps.ToArray()));
            steps.Clear();
            duration = TimeSpan.Zero;
            gap = attempted = false;
        }
        foreach (var s in source.DistinctBy(s => s.Id).OrderBy(s => s.At))
        {
            if (steps.Count == 0)
            {
                if (s.Kind == IncidentStepKind.Failure) steps.Add(s);
                continue;
            }
            // 旧进程的迟到结果没有事件关联或探针，不能结束由新版本确认的中断。
            if (s.Session == "v1" && steps[0].Session != "v1") continue;
            var previous = steps[^1];
            var elapsed = s.At - previous.At;
            var missing = s.Session != previous.Session || s.Kind == IncidentStepKind.Boundary ||
                previous.Kind == IncidentStepKind.Boundary || (previous.MaxSilenceSeconds > 0 && elapsed.TotalSeconds > previous.MaxSilenceSeconds);
            if (missing)
            {
                gap = true;
                if (previous.Kind != IncidentStepKind.Boundary && s.Kind != IncidentStepKind.Boundary)
                    steps.Add(new($"gap-{s.Id}", s.At, IncidentStepKind.Boundary, s.Actor, s.Session, Detail: "期间缺少观测"));
            }
            else duration += elapsed;
            steps.Add(s);
            attempted |= s.Kind is IncidentStepKind.SwitchAttempt or IncidentStepKind.ReconnectAttempt or IncidentStepKind.ActionStarted;
            if (s.Kind == IncidentStepKind.PublicVerified)
                Finish(s.AfterAction ? IncidentOutcome.RecoveredAfterAction : gap || attempted || steps[0].Session == "v1"
                    ? IncidentOutcome.CauseUnknown : IncidentOutcome.NaturalRecovery);
            else if (s.Kind == IncidentStepKind.LegacyRestored) Finish(IncidentOutcome.CauseUnknown);
        }
        if (steps.Count != 0) Finish(IncidentOutcome.Open);
        result.Reverse();
        return result;
    }
}
