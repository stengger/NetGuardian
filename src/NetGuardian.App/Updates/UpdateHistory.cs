using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;

namespace NetGuardian.App.Updates;

internal sealed record UpdateHistory(bool Success, string Version, DateTime Time, string Stage,
    string Message, bool? RollbackSucceeded, string? LogPath)
{
    public static UpdateHistory? Load(string root, Action<FileSystemInfo> validate)
    {
        var file = new FileInfo(Path.Combine(root, "last-result.json"));
        try
        {
            if (!file.Exists) return null;
            validate(file);
            using var input = file.OpenRead();
            if (input.Length > 65536) return null;
            using var document = JsonDocument.Parse(input);
            var result = document.RootElement;
            string Read(string key) => result.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
                ? item.GetString()!.Trim() : "";
            var stage = Read("Stage");
            if (stage == "Installed" || !result.TryGetProperty("Success", out var success)) return null;
            var version = Read("Version");
            var job = Read("JobDirectory");
            // 旧作业只接受本机固定目录下的 GUID，不跟随结果文件中的任意路径。
            string? log = null;
            if (Guid.TryParseExact(Path.GetFileName(job), "D", out var id))
            {
                var expected = Path.Combine(root, "jobs", id.ToString("D"));
                if (expected.Equals(job, StringComparison.OrdinalIgnoreCase))
                    log = Path.Combine(expected, "update.log");
            }
            return new(success.GetBoolean(), version.Length > 0 ? version : "—", file.LastWriteTime, stage,
                Read("Message"), result.TryGetProperty("RollbackSucceeded", out var rollback) &&
                rollback.ValueKind is JsonValueKind.True or JsonValueKind.False ? rollback.GetBoolean() : null, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public string Details(Localizer text)
    {
        var status = RollbackSucceeded switch
        {
            true => "UpdateRollbackDone",
            _ when Stage is "Preparing" or "WaitingForExit" or "CheckingFiles" => "UpdateNotInstalled",
            false when Stage is "StoppingBackground" or "Installing" or "RestoringTasks" or "RollbackFailedAfterLaunchFailure" => "UpdateRollbackFailed",
            _ => "UpdateRollbackUnknown"
        };
        return (Message.Length == 0 ? text.T("UpdateNoReason") : Message) + Environment.NewLine +
            string.Format(text.T("UpdateStage"), StageName(text), text.T(status));
    }

    private string StageName(Localizer text)
    {
        if (Stage.Length == 0) return "—";
        return Stage is "Preparing" or "WaitingForExit" or "CheckingFiles" or "StoppingBackground" or "Installing"
            or "RestoringTasks" or "RestartFailed" or "RolledBackAfterLaunchFailure" or "RollbackFailedAfterLaunchFailure"
            ? $"{text.T("UpdateStage" + Stage)} ({Stage})" : Stage;
    }

    public string ReadLog(Localizer text, Action<FileSystemInfo> validate)
    {
        if (LogPath is null) return text.T("UpdateLogUnavailable");
        try
        {
            var file = new FileInfo(LogPath);
            validate(file.Directory!.Parent!);
            validate(file.Directory);
            validate(file);
            using var stream = file.OpenRead();
            if (stream.Length > 256 * 1024) return text.T("UpdateLogTooLarge");
            using var reader = new StreamReader(stream);
            var content = reader.ReadToEnd().Trim();
            return content.Length > 0 ? content : text.T("UpdateLogMissing");
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return text.T("UpdateLogMissing");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return text.T("UpdateLogUnavailable");
        }
    }

    public static string Redact(string value) =>
        Regex.Replace(DiagnosticTextRedactor.Redact(value, Array.Empty<string>()),
            @"(?i)([a-z]:[\\/]+Users[\\/]+)[^\\/:\r\n]+", "$1***", RegexOptions.None, TimeSpan.FromSeconds(1));
}
