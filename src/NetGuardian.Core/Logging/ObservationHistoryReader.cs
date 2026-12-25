using System.Text.Json;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Logging;

/// <summary>增量读取各目录的月日志。仅消费完整行，按事件标识去重，旧日志原地只读。</summary>
public sealed class ObservationHistoryReader(IEnumerable<string> directories)
{
    private readonly MonthlyJournalDirectoryReader<NetworkObservation> _reader = new(directories, ParseObservation);
    private IReadOnlyList<NetworkObservation> _observations = [];
    public IReadOnlyList<string> Errors => _reader.Errors;

    public IReadOnlyList<NetworkObservation> Read()
    {
        if (_reader.TryReadUpdated(out var items))
        {
            _observations = items
                .GroupBy(o => o.Id, StringComparer.Ordinal)
                .SelectMany(g => g.Distinct().Count() == 1
                    ? g.Take(1)
                    : g.Distinct().Select(o => o with { State = ObservationState.Unknown }))
                .Distinct()
                .OrderBy(o => o.At)
                .ToArray();
        }
        return _observations;
    }

    private static NetworkObservation? ParseObservation(string path, long lineNumber, string line)
    {
        var r = JsonSerializer.Deserialize<JournalRecord>(line);
        if (r?.Timestamp is null || r.Timestamp == default) return null;
        if (r.Schema == 2 && r.Type == "observation" && r.Observation is { } observation
            && !string.IsNullOrWhiteSpace(observation.Id) && !string.IsNullOrWhiteSpace(observation.Session)
            && observation.At == r.Timestamp && Enum.IsDefined(observation.State) && observation.MaxSilenceSeconds > 0)
            return observation;
        return null;
    }
}
