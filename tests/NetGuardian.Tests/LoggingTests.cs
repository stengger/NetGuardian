using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.Tests;

public sealed class FileLogSinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"netguardian-logs-{Guid.NewGuid():N}");

    [Fact]
    public void Write_CreatesDailyFileWithLine()
    {
        using (var sink = new FileLogSink(_dir, retentionDays: 14))
        {
            sink.Write("hello world");
        } // Dispose flushes

        var file = Path.Combine(_dir, $"app-{DateTimeOffset.Now:yyyyMMdd}.log");
        Assert.True(File.Exists(file));
        Assert.Contains("hello world", File.ReadAllText(file));
    }

    [Fact]
    public void Cleanup_DeletesFilesOlderThanRetention()
    {
        Directory.CreateDirectory(_dir);
        var oldFile = Path.Combine(_dir, $"app-{DateTimeOffset.Now.AddDays(-30):yyyyMMdd}.log");
        var recentFile = Path.Combine(_dir, $"app-{DateTimeOffset.Now.AddDays(-2):yyyyMMdd}.log");
        File.WriteAllText(oldFile, "old");
        File.WriteAllText(recentFile, "recent");

        using (var sink = new FileLogSink(_dir, retentionDays: 14))
        {
            sink.Write("trigger cleanup");
        }

        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(recentFile));
    }

    [Fact]
    public void RetentionDays_IsClamped()
    {
        using var sink = new FileLogSink(_dir, retentionDays: 5000);
        Assert.Equal(90, sink.RetentionDays);
    }

    [Fact]
    public void MultipleSinks_CanAppendSameDailyFile()
    {
        using (var first = new FileLogSink(_dir))
        using (var second = new FileLogSink(_dir))
        {
            Parallel.For(0, 200, index =>
            {
                first.Write($"first-{index}");
                second.Write($"second-{index}");
            });
        }

        var file = Path.Combine(_dir, $"app-{DateTimeOffset.Now:yyyyMMdd}.log");
        var text = File.ReadAllText(file);
        Assert.Contains("first-199", text);
        Assert.Contains("second-199", text);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}

public sealed class EventJournalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"netguardian-journal-{Guid.NewGuid():N}");

    private EventJournal Journal() => new(_dir);

    [Fact]
    public void RecordCheck_WritesFailuresAndSamplesHealthy()
    {
        var journal = Journal();
        journal.RecordCheck(NetworkState.Healthy, ok: true);      // first healthy -> written
        journal.RecordCheck(NetworkState.Healthy, ok: true);      // within an hour -> skipped
        journal.RecordCheck(NetworkState.InternetIssue, ok: false); // failure -> written
        journal.RecordCheck(NetworkState.Healthy, ok: true);      // first healthy after failure -> written

        var file = Path.Combine(_dir, $"events-{DateTimeOffset.Now:yyyyMM}.jsonl");
        Assert.True(File.Exists(file));
        Assert.Equal(3, File.ReadAllLines(file).Count(line => !string.IsNullOrWhiteSpace(line)));
    }

    [Fact]
    public void GetSummary_CountsEpisodesAttemptsAndSuccesses()
    {
        var journal = Journal();
        // Episode 1: fail, fail, recover successfully.
        journal.RecordCheck(NetworkState.InternetIssue, ok: false);
        journal.RecordCheck(NetworkState.InternetIssue, ok: false);
        journal.RecordRecoveryStarted(2);
        journal.RecordRecoveryResult(true, "Backup");
        journal.RecordCheck(NetworkState.Healthy, ok: true);
        // Episode 2: fail, recovery fails.
        journal.RecordCheck(NetworkState.DnsIssue, ok: false);
        journal.RecordRecoveryStarted(1);
        journal.RecordRecoveryResult(false, null);

        var summary = journal.GetSummary(days: 7);
        Assert.Equal(2, summary.OutageEpisodes);
        Assert.Equal(2, summary.RecoveryAttempts);
        Assert.Equal(1, summary.RecoverySuccesses);
    }

    [Fact]
    public void 写入事件时只清理超出保留期的完整月份()
    {
        Directory.CreateDirectory(_dir);
        foreach (var name in new[] { "events-202607.jsonl", "events-202608.jsonl", "events-202610.jsonl",
            "events-202613.jsonl", "events-202601.jsonl.bak", "app-20260101.log" })
            File.WriteAllText(Path.Combine(_dir, name), "历史记录");
        var clock = new JournalClock(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var journal = new EventJournal(_dir, clock);

        journal.RecordRecoveryStarted(1);
        Assert.False(File.Exists(Path.Combine(_dir, "events-202607.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dir, "events-202608.jsonl")));

        clock.Now = clock.Now.AddDays(1);
        journal.RecordRecoveryResult(true, "备用网络");
        Assert.False(File.Exists(Path.Combine(_dir, "events-202608.jsonl")));
        foreach (var name in new[] { "events-202610.jsonl", "events-202611.jsonl", "events-202613.jsonl",
            "events-202601.jsonl.bak", "app-20260101.log" })
            Assert.True(File.Exists(Path.Combine(_dir, name)), name);
    }

    [Fact]
    public void 清理后仍能统计跨月的近七天事件()
    {
        var clock = new JournalClock(new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero));
        var journal = new EventJournal(_dir, clock);
        journal.RecordCheck(NetworkState.InternetIssue, ok: false);
        journal.RecordRecoveryStarted(1);
        var expired = Path.Combine(_dir, "events-202601.jsonl");
        File.WriteAllText(expired, "过期记录");

        clock.Now = clock.Now.AddDays(1);
        journal.RecordRecoveryResult(true, "备用网络");
        journal.RecordCheck(NetworkState.Healthy, ok: true);

        Assert.False(File.Exists(expired));
        Assert.Equal(new WeeklySummary(1, 1, 1), journal.GetSummary());
    }

    [Fact]
    public void 旧版结果落入新窗口时不重复计入已过期的尝试()
    {
        var clock = new JournalClock(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var journal = new EventJournal(_dir, clock);
        journal.RecordCheck(NetworkState.DnsIssue, false);
        journal.RecordRecoveryStarted(1);
        clock.Now = clock.Now.AddMinutes(1);
        journal.RecordRecoveryResult(true, "测试网络");
        journal.RecordCheck(NetworkState.Healthy, true);
        Assert.Equal(new WeeklySummary(1, 1, 1), journal.GetSummary());
        clock.Now = clock.Now.AddDays(7).AddSeconds(-30);
        Assert.Equal(new WeeklySummary(0, 0, 0), journal.GetSummary());
    }

    [Fact]
    public void 旧版已开启的轮次仅接纳一次升级恢复结果且忽略孤立结果()
    {
        var clock = new JournalClock(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var journal = new EventJournal(_dir, clock);
        journal.RecordRecoveryResult(true, "孤立结果");
        journal.RecordCheck(NetworkState.WifiDisconnected, false);
        journal.RecordRecoveryStarted(1);
        // 旧版的普通恢复失败后，设备升级成功仍属于同一轮。
        journal.RecordRecoveryResult(false, null);
        File.AppendAllText(Path.Combine(_dir, "events-202612.jsonl"),
            """{"ts":"2026-12-01T12:00:00Z","type":"recovery","action":"connected","severity":"high"}""" + Environment.NewLine);
        journal.RecordRecoveryResult(true, "重复结果");
        journal.RecordCheck(NetworkState.Healthy, true);
        journal.RecordRecoveryStarted(2);
        clock.Now = clock.Now.AddHours(1); // 健康记录按小时采样，确保恢复边界确实落盘。
        journal.RecordCheck(NetworkState.Healthy, true);
        journal.RecordRecoveryResult(true, "已结束");
        Assert.Equal(new WeeklySummary(1, 2, 1), journal.GetSummary());
    }

    private sealed class JournalClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public void GetSummary_EmptyJournal_ReturnsZeros()
    {
        var summary = Journal().GetSummary();
        Assert.Equal(new WeeklySummary(0, 0, 0), summary);
    }

    [Fact]
    public void GetSummary_SkipsCorruptedLines()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, $"events-{DateTimeOffset.Now:yyyyMM}.jsonl");
        File.WriteAllLines(file,
        [
            "{not json",
            $$"""{"ts":"{{DateTimeOffset.Now:O}}","type":"recovery","action":"started"}"""
        ]);

        var summary = Journal().GetSummary();
        Assert.Equal(1, summary.RecoveryAttempts);
    }

    [Fact]
    public void MultipleJournals_CanAppendSameMonthlyFile()
    {
        var first = Journal();
        var second = Journal();

        Parallel.For(0, 100, index =>
        {
            first.RecordRecoveryStarted(index);
            second.RecordRecoveryStarted(index);
        });

        var file = Path.Combine(_dir, $"events-{DateTimeOffset.Now:yyyyMM}.jsonl");
        Assert.Equal(200, File.ReadAllLines(file).Count(line => !string.IsNullOrWhiteSpace(line)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
