using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using NetGuardian.Core.Localization;

namespace NetGuardian.App;

internal sealed record LogExportOptions(bool All = false, bool IncludeCrashes = false, bool IncludeLegacy = false);
internal sealed record LogExportResult(string Folder, int Copied, int Skipped, int Failed, int InvalidRecords);

internal static class EventLogExporter
{
    internal static Dictionary<string, string> Sources(string user, string machine, string? app, string journal)
    {
        var sources = new Dictionary<string, string>();
        foreach (var (name, path) in new[] { ("user", user), ("machine", machine), ("app", app), ("journal", journal) })
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!sources.Values.Contains(full, StringComparer.OrdinalIgnoreCase)) sources.Add(name, full);
        }
        return sources;
    }

    internal static LogExportResult Export(string parent, IReadOnlyDictionary<string, string> sources,
        LogExportOptions options, Localizer localizer, DateTimeOffset now)
    {
        var folder = Path.Combine(parent, $"NetGuardian-Logs-{now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var details = new StringBuilder();
        int copied = 0, skipped = 0, failed = 0, invalid = 0;
        foreach (var (source, directory) in sources)
        {
            try
            {
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                {
                    var name = file.Name;
                    var journal = Matches(name, "events-", ".jsonl");
                    var legacy = Matches(name, "crash-legacy-", ".log");
                    var crash = legacy || name.Equals("crash.log", StringComparison.OrdinalIgnoreCase)
                        || Matches(name, "crash.", ".log");
                    if (!journal && !crash && !Matches(name, "app-", ".log")) continue;
                    try
                    {
                        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                            (crash && (!options.IncludeCrashes ||
                            ((legacy || file.Length > CrashLogWriter.MaxBytes) && !options.IncludeLegacy))))
                        {
                            skipped++;
                            continue;
                        }
                        var target = Directory.CreateDirectory(Path.Combine(folder, source));
                        var path = Path.Combine(target.FullName, name);
                        if (Copy(file.FullName, path, journal, options.All, now, ref invalid))
                        {
                            copied++;
                            details.AppendLine($"+ {source}/{name}");
                        }
                        else skipped++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        failed++;
                        details.AppendLine($"! {source}/{name} ({ex.GetType().Name})");
                    }
                }
            }
            catch (DirectoryNotFoundException) { /* 尚未生成该来源的日志。 */ }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                details.AppendLine($"! {source}/ ({ex.GetType().Name})");
            }
        }

        var result = new LogExportResult(folder, copied, skipped, failed, invalid);
        using var notes = new StreamWriter(new FileStream(Path.Combine(folder, "README.txt"), FileMode.CreateNew, FileAccess.Write));
        notes.WriteLine($"NetGuardian  {now:O}");
        notes.WriteLine(localizer.T("LogExportWarning"));
        notes.WriteLine(localizer.T("LogExportSources"));
        notes.WriteLine(options.All ? localizer.T("IncidentAllLogs") : $"{localizer.T("UiLastSevenDays")}  {StartOfRange(now):O} – {now:O}");
        if (options.IncludeCrashes) notes.WriteLine(localizer.T("LogExportCrash"));
        if (options.IncludeCrashes && options.IncludeLegacy) notes.WriteLine(localizer.T("LogExportLegacy"));
        notes.WriteLine(Summary(result, localizer));
        notes.Write(details);
        return result;
    }

    internal static string Summary(LogExportResult result, Localizer localizer) =>
        string.Format(localizer.T("LogExportSummary"), result.Copied, result.Skipped, result.Failed, result.InvalidRecords);

    private static DateTimeOffset StartOfRange(DateTimeOffset now) => new(now.LocalDateTime.Date.AddDays(-6));

    private static bool Matches(string name, string prefix, string suffix) =>
        name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    private static bool Copy(string source, string destination, bool journal, bool all, DateTimeOffset now, ref int invalid)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // 只在完整写入后公布文件名。目标冲突时只清理本次创建的临时文件。
        var temp = destination + ".partial";
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (output)
            {
                if (all) input.CopyTo(output);
                else
                {
                    using var reader = new StreamReader(input);
                    using var writer = new StreamWriter(output);
                    bool? include = null;
                    var from = StartOfRange(now);
                    while (reader.ReadLine() is { } line)
                    {
                        if (Timestamp(line, journal, out var time)) include = time >= from && time <= now;
                        else if (journal || include is null)
                        {
                            if (!string.IsNullOrWhiteSpace(line)) invalid++;
                            continue;
                        }
                        // 普通日志和崩溃堆栈的续行沿用首行时间。
                        if (include == true) writer.WriteLine(line);
                    }
                    writer.Flush();
                    if (output.Length == 0) return false;
                }
            }
            File.Move(temp, destination);
            return true;
        }
        finally { File.Delete(temp); }
    }

    private static bool Timestamp(string line, bool journal, out DateTimeOffset time)
    {
        time = default;
        if (!journal)
            return line.Length >= 26 && DateTimeOffset.TryParseExact(line.AsSpan(0, 26),
                "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("ts", out var ts) && ts.ValueKind == JsonValueKind.String &&
                ts.TryGetDateTimeOffset(out time);
        }
        catch (JsonException) { return false; }
    }
}
