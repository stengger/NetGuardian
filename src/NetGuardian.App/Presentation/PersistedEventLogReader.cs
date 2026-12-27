using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Recovery;

namespace NetGuardian.App.Presentation;

internal sealed record PersistedLogEntry(string Id, DateTimeOffset Time, string Message,
    UiLogLevel Level, UiLogSource Source, string? DisplayMessage = null, bool IsRecoveryEvent = false, string? DisplayKey = null);

internal sealed record PersistedLogReadResult(IReadOnlyList<PersistedLogEntry> Entries, IReadOnlyList<string> Errors);

/// <summary>只读增量加载日志，不参与监控，不把导入的记录再次写回磁盘。</summary>
internal sealed class PersistedEventLogReader
{
    private static readonly Regex Header = new(@"^(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} [+-]\d{2}:\d{2})  (?<message>.*)$", RegexOptions.Compiled);
    private static readonly Regex Tag = new(@"^\[(?<level>Information|Warning|Error)/(?<source>Interface|Monitor|Diagnostic|Network|Recovery)\] (?<message>[\s\S]*)$", RegexOptions.Compiled);
    private readonly string[] _directories;
    private readonly int _capacity;
    private readonly TimeProvider _time;
    private readonly Localizer _localizer;
    private readonly Dictionary<string, FileCursor> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _lastCheckOk = new(StringComparer.OrdinalIgnoreCase);

    public PersistedEventLogReader(IEnumerable<string> directories, int capacity = 500,
        TimeProvider? timeProvider = null, Localizer? localizer = null)
    {
        _directories = directories.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _capacity = Math.Max(1, capacity);
        _time = timeProvider ?? TimeProvider.System;
        _localizer = localizer ?? new Localizer();
    }

    public PersistedLogReadResult Read()
    {
        var now = _time.GetLocalNow();
        var from = now.AddDays(-7);
        var normal = new Dictionary<string, PersistedLogEntry>();
        var recovery = new Dictionary<string, PersistedLogEntry>();
        var errors = new List<string>();
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in _directories)
        {
            try
            {
                var paths = Directory.EnumerateFiles(directory).Where(path => InWindow(path, from, now))
                    .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal).ToArray();
                foreach (var path in paths)
                {
                    active.Add(path);
                    if (!_files.TryGetValue(path, out var cursor)) _files[path] = cursor = new FileCursor();
                    try
                    {
                        var journal = Path.GetFileName(path).StartsWith("events-", StringComparison.Ordinal);
                        cursor.Read(
                            path,
                            () => _lastCheckOk.Remove(Path.GetDirectoryName(path)!),
                            (offset, line) =>
                            {
                                if (journal)
                                {
                                    try
                                    {
                                        var entry = ParseJournal(path, offset, line, from, now);
                                        if (entry is not null) KeepLatest(recovery, entry);
                                    }
                                    catch (JsonException ex) { if (errors.Count < 4) errors.Add($"{Path.GetFileName(path)}：{ex.Message}"); }
                                }
                                else
                                {
                                    var match = Header.Match(line);
                                    if (match.Success && DateTimeOffset.TryParseExact(match.Groups["time"].Value,
                                        "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
                                    {
                                        if (cursor.Current is not null && cursor.Changed) AddCurrent(cursor, normal, recovery, from, now);
                                        cursor.Current = new($"{path}|{cursor.Generation}|{offset:D20}", timestamp, match.Groups["message"].Value,
                                            UiLogLevel.Information, UiLogSource.Background);
                                        cursor.Changed = true;
                                    }
                                    else if (cursor.Current is not null)
                                    {
                                        if (Encoding.UTF8.GetByteCount(cursor.Current.Message) + 1 + Encoding.UTF8.GetByteCount(line) > FileCursor.MaxLineBytes)
                                        {
                                            if (cursor.Changed) AddCurrent(cursor, normal, recovery, from, now);
                                            cursor.Current = null;
                                            cursor.Changed = false;
                                            if (errors.Count < 4) errors.Add($"{Path.GetFileName(path)}：单条日志详情过长，已截断后续行；完整内容可导出查看。");
                                        }
                                        else
                                        {
                                            cursor.Current = cursor.Current with { Message = cursor.Current.Message + "\n" + line };
                                            cursor.Changed = true;
                                        }
                                    }
                                }
                            },
                            onOversizedLine: () =>
                            {
                                if (!journal && cursor.Current is not null && cursor.Changed) AddCurrent(cursor, normal, recovery, from, now);
                                // 清空当前多行记录，避免超长行之后的续行错误拼到前一条日志。
                                cursor.Current = null;
                                cursor.Changed = false;
                                if (errors.Count < 4) errors.Add($"{Path.GetFileName(path)}：日志行过长，已跳过该行；完整内容可导出查看。");
                            });
                        if (!journal && cursor.Current is not null && cursor.Changed) AddCurrent(cursor, normal, recovery, from, now);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { if (errors.Count < 4) errors.Add($"{Path.GetFileName(path)}：{ex.Message}"); }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { if (errors.Count < 4) errors.Add($"{directory}：{ex.Message}"); }
        }
        foreach (var path in _files.Keys.Where(path => !active.Contains(path)).ToArray()) _files.Remove(path);
        return new(normal.Values.Concat(recovery.Values).OrderBy(entry => entry.Time).ThenBy(entry => entry.Id, StringComparer.Ordinal).ToArray(),
            errors.Distinct().Take(4).ToArray());
    }

    private static bool InWindow(string path, DateTimeOffset from, DateTimeOffset now)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith("app-", StringComparison.Ordinal) && name.EndsWith(".log", StringComparison.Ordinal)
            && DateTime.TryParseExact(name[4..^4], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day.Date >= from.Date && day.Date <= now.Date;
        if (name.StartsWith("events-", StringComparison.Ordinal) && name.EndsWith(".jsonl", StringComparison.Ordinal)
            && DateTime.TryParseExact(name[7..^6], "yyyyMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            return month.Year * 12 + month.Month >= from.Year * 12 + from.Month
                && month.Year * 12 + month.Month <= now.Year * 12 + now.Month;
        return false;
    }

    private void KeepLatest(Dictionary<string, PersistedLogEntry> entries, PersistedLogEntry entry)
    {
        entries[entry.Id] = entry;
        if (entries.Count > _capacity) entries.Remove(entries.Values.MinBy(value => value.Time)!.Id);
    }

    private void AddCurrent(FileCursor cursor, Dictionary<string, PersistedLogEntry> normal,
        Dictionary<string, PersistedLogEntry> recovery, DateTimeOffset from, DateTimeOffset now)
    {
        var entry = cursor.Current!;
        cursor.Changed = false;
        if (entry.Time < from || entry.Time > now) return;
        var tag = Tag.Match(entry.Message);
        if (tag.Success)
        {
            var source = Enum.Parse<UiLogSource>(tag.Groups["source"].Value);
            entry = entry with { Message = tag.Groups["message"].Value, Level = Enum.Parse<UiLogLevel>(tag.Groups["level"].Value),
                Source = source, IsRecoveryEvent = source == UiLogSource.Recovery };
        }
        else
        {
            var kind = entry.Message.Split('：', 2)[0];
            bool step = kind is "RecoverySwitchWifi" or "RecoveryReconnectCurrent";
            entry = entry with { Level = BackgroundLevel(entry.Message), DisplayMessage = BackgroundMessage(entry.Message),
                IsRecoveryEvent = step, Source = step ? UiLogSource.Recovery : UiLogSource.Background };
        }
        KeepLatest(entry.IsRecoveryEvent || entry.Source == UiLogSource.Network ? recovery : normal, entry);
    }

    private PersistedLogEntry? ParseJournal(string path, long offset, string line, DateTimeOffset from, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var record = JsonSerializer.Deserialize<JournalRecord>(line);
        if (record is null || record.Timestamp < from || record.Timestamp > now) return null;
        string? display = null;
        string? displayKey = null;
        var level = UiLogLevel.Information;
        var directory = Path.GetDirectoryName(path)!;
        if (record.Type == "check" && record.Ok is bool ok)
        {
            var previous = !_lastCheckOk.TryGetValue(directory, out var value) || value;
            _lastCheckOk[directory] = ok;
            if (!ok && previous)
            {
                display = string.Format(_localizer.T("LogOutageDetected"), StateText(record.State));
                level = UiLogLevel.Warning;
            }
            else if (ok && !previous) display = _localizer.T("LogConnectivityRestored");
        }
        else if (record.Type == "computer-restart")
        {
            // 文本日志仍可在后台来源查看。恢复筛选只认结构化记录，不能把命令接受等同于实际重启。
            var stage = ReadRestartStage(record);
            level = stage is ComputerRestartStage.Rejected or ComputerRestartStage.Failed
                or ComputerRestartStage.TimedOut or ComputerRestartStage.BudgetUnavailable
                ? UiLogLevel.Error : UiLogLevel.Warning;
            displayKey = stage is null ? "LogComputerRestartUnknown" : $"LogComputerRestart{stage}";
            display = _localizer.T(displayKey);
        }
        else if (record.Type == "high-risk" || record.Type == "recovery" && record.Severity == "high"
            && record.State?.StartsWith("high-risk:", StringComparison.Ordinal) == true)
        {
            // 旧日志把单项设备动作也写成 connected / failed。先识别动作，避免显示成整轮结论。
            var legacy = record.Type == "recovery";
            var action = legacy ? record.State!.Split(':')[1] : record.Action;
            bool? commandOk = legacy ? !record.State!.EndsWith(":command-failed", StringComparison.Ordinal)
                : record.State switch { "command-ok" => true, "command-failed" => false, _ => null };
            bool? networkOk = legacy ? record.Action == "connected" : record.Ok;
            display = _localizer.HighRiskAction(action, commandOk, networkOk);
            if (commandOk != true || networkOk != true) level = UiLogLevel.Warning;
        }
        else if (record.Type == "recovery")
        {
            display = record.Action switch
            {
                "started" => string.Format(_localizer.T("RecoveryStarted"), record.State ?? "—"),
                "connected" => string.Format(_localizer.T("LogRecoverySucceeded"), record.Ssid ?? "—"),
                "failed" => _localizer.T("LogRecoveryFailed"),
                _ => null
            };
            if (record.Action == "failed") level = UiLogLevel.Error;
            if (record.Severity == "high" && display is not null)
                display += " " + string.Format(_localizer.T("LogHighRiskDetails"), record.State ?? "—");
        }
        // 时间戳相同时按数值偏移排序，跨过十进制位数边界也保留原有阶段顺序。
        return display is null ? null : new($"{path}|{_files[path].Generation}|{offset:D20}", record.Timestamp,
            line, level, UiLogSource.Recovery, display, true, displayKey);
    }

    private static ComputerRestartStage? ReadRestartStage(JournalRecord record)
    {
        if (!Enum.TryParse<ComputerRestartStage>(record.Action, out var stage)
            || !Enum.IsDefined(stage) || stage.ToString() != record.Action) return null;
        // 日志由协调器按实际退出码生成。冲突或未来格式仅显示原文供复核。
        return stage switch
        {
            ComputerRestartStage.Accepted when record.State != "0" => null,
            ComputerRestartStage.Rejected when !int.TryParse(record.State, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var code) || code is 0 or 124 => null,
            ComputerRestartStage.TimedOut when record.State is not (null or "124") => null,
            _ => stage
        };
    }

    private string StateText(string? state) => Enum.TryParse<NetworkState>(state, out var parsed)
        ? _localizer.T(parsed.ToString()) : state ?? "—";

    private static UiLogLevel BackgroundLevel(string message)
    {
        var kind = message.Split('：', 2)[0];
        if (kind is "RecoveryFailed" or "CheckError" or "WifiAdapterEnableFailed") return UiLogLevel.Error;
        if (kind is "RecoveryStarted" or "HighRiskActionStarted") return UiLogLevel.Warning;
        var colon = message.IndexOf('：');
        if (colon >= 0 && kind is ("轻量检测" or "完整诊断"))
        {
            var state = message[(colon + 1)..].Split('，', 2)[0].Trim();
            if (Enum.TryParse<NetworkState>(state, out var parsed) && parsed != NetworkState.Healthy) return UiLogLevel.Warning;
        }
        return UiLogLevel.Information;
    }

    private string BackgroundMessage(string message)
    {
        var colon = message.IndexOf('：');
        if (colon < 0) return message;
        var kind = message[..colon];
        var argument = message[(colon + 1)..].Split(" | ", StringSplitOptions.None)[0].Trim();
        var translated = kind switch
        {
            "MonitorStarted" => _localizer.T("MonitorStartedLog"),
            "MonitorStopped" => _localizer.T("MonitorStoppedLog"),
            "RecoveryStarted" => string.Format(_localizer.T("RecoveryStarted"), argument),
            "RecoveryDnsFlush" => _localizer.T("RecoveryDnsFlush"),
            "RecoveryReconnectCurrent" => string.Format(_localizer.T("RecoveryReconnectCurrent"), argument),
            "RecoverySwitchWifi" => string.Format(_localizer.T("RecoverySwitchWifi"), argument),
            "RecoveryWifiConnected" => string.Format(_localizer.T("LogRecoverySucceeded"), argument),
            "RecoveryFailed" => _localizer.T("LogRecoveryFailed"),
            _ => message
        };
        return translated;
    }

    /// <summary>复用公共增量完整行游标，保留多行详情聚合、超长行跳过与重置状态。</summary>
    private sealed class FileCursor
    {
        public const int MaxLineBytes = 256 * 1024;
        private readonly IncrementalLineFileCursor _cursor = new(MaxLineBytes);
        public int Generation => _cursor.Generation;
        public PersistedLogEntry? Current { get; set; }
        public bool Changed { get; set; }

        public void Read(string path, Action reset, Action<long, string> accept, Action onOversizedLine)
        {
            _cursor.Read(
                path,
                onReset: () =>
                {
                    Current = null;
                    Changed = false;
                    reset();
                },
                onLine: (_, offset, line) => accept(offset, line),
                onOversizedLine: (_, _) => onOversizedLine());
        }
    }
}
