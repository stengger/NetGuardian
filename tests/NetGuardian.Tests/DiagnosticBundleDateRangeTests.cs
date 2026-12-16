using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Network;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DiagnosticBundleDateRangeTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("NetGuardian-range-").FullName;
    private readonly DateTime today = DateTime.Today;

    [Theory]
    [InlineData("events", "ts", DiagnosticExportMode.Privacy)]
    [InlineData("quality-baseline", "Timestamp", DiagnosticExportMode.Detailed)]
    public void 按本地日筛选乱序记录并报告日期和坏行(string prefix, string field, DiagnosticExportMode mode)
    {
        var name = $"{prefix}-{today:yyyyMM}.jsonl";
        var start = today.AddDays(-2);
        string Row(DateTime local, int id) =>
            JsonSerializer.Serialize(new Dictionary<string, object> { [field] = local.ToUniversalTime(), ["id"] = id });
        Write(name, string.Join('\n', Row(today.AddDays(1), 1), Row(today, 2), Row(start.AddTicks(-1), 3),
            "broken", "[]", "{}", $"{{\"{field}\":42}}", $"{{\"{field}\":\"invalid\"}}", Row(start, 4)));
        Write($"app-{today.AddDays(1):yyyyMMdd}.log", "future");
        using var zip = Export(3, mode);
        var lines = Read(zip, $"logs/{name}").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { 2, 4 }, lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("id").GetInt32()));
        Assert.Null(zip.GetEntry($"logs/app-{today.AddDays(1):yyyyMMdd}.log"));
        var file = Detail(zip, $"logs/{name}");
        Assert.Equal(9, file.GetProperty("originalCount").GetInt32());
        Assert.Equal(2, file.GetProperty("exportedCount").GetInt32());
        Assert.Equal(5, file.GetProperty("invalidCount").GetInt32());
        Assert.Equal(2, file.GetProperty("outOfRangeCount").GetInt32());
        Assert.Equal($"{start:yyyy-MM-dd}", file.GetProperty("startLocalDate").GetString());
        Assert.Equal($"{today:yyyy-MM-dd}", file.GetProperty("endLocalDate").GetString());
        Assert.False(file.GetProperty("truncated").GetBoolean());
        Assert.False(file.GetProperty("readFailed").GetBoolean());
    }

    [Fact]
    public void 无有效记录时省略月卷但保留统计和跨文件隐私映射()
    {
        var name = $"events-{today:yyyyMM}.jsonl";
        Write(name, "{\"ssid\":\"OnlyInEvent\"}\n" +
            JsonSerializer.Serialize(new { ts = today.AddDays(-1), ssid = "YesterdayOnly" }));
        var app = $"app-{today:yyyyMMdd}.log";
        Write(app, "OnlyInEvent YesterdayOnly");
        using var zip = Export(1);
        Assert.Null(zip.GetEntry($"logs/{name}"));
        var file = Detail(zip, $"logs/{name}");
        Assert.Equal(0, file.GetProperty("exportedCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, file.GetProperty("startLocalDate").ValueKind);
        Assert.Matches(@"^WiFi-\d+ WiFi-\d+$", Read(zip, $"logs/{app}"));
    }

    [Fact]
    public void 只读末尾完整行并在清单区分截断和独占锁定()
    {
        var name = $"quality-baseline-{today:yyyyMM}.jsonl";
        var row = JsonSerializer.Serialize(new { Timestamp = today, id = 42 });
        var input = new string('界', 2_000_000) + "\n" + row + "\n";
        Write(name, input);
        var locked = $"events-{today:yyyyMM}.jsonl";
        using var handle = File.Open(Write(locked, "private"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var zip = Export(1);
        var file = Detail(zip, $"logs/{name}");
        Assert.True(file.GetProperty("truncated").GetBoolean());
        Assert.Equal(Encoding.UTF8.GetByteCount(input), file.GetProperty("originalBytes").GetInt64());
        Assert.Equal(1, file.GetProperty("exportedCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, file.GetProperty("originalCount").ValueKind);
        Assert.Equal(1, file.GetProperty("scannedCount").GetInt32());
        var sample = JsonSerializer.Deserialize<JsonElement>(Read(zip, $"logs/{name}"));
        Assert.Equal(42, sample.GetProperty("id").GetInt32());
        Assert.Equal(new DateTimeOffset(today), sample.GetProperty("Timestamp").GetDateTimeOffset());
        Assert.Null(zip.GetEntry($"logs/{locked}"));
        Assert.True(Detail(zip, $"logs/{locked}").GetProperty("readFailed").GetBoolean());
        Assert.DoesNotContain(directory, Read(zip, "manifest.json"));
    }

    [Theory]
    [InlineData("events", "ts")]
    [InlineData("quality-baseline", "Timestamp")]
    public void 相邻月卷带偏移量的时间按本地日判断(string prefix, string field)
    {
        var midnight = new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local));
        var stamp = midnight.ToOffset(TimeSpan.FromHours(-14));
        var name = $"{prefix}-{stamp:yyyyMM}.jsonl";
        Write(name, JsonSerializer.Serialize(new Dictionary<string, DateTimeOffset> { [field] = stamp }));
        var output = Path.Combine(directory, "offset.zip");
        DiagnosticBundleExporter.ExportAt(output, new AppSettings(), directory,
            new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], midnight), 1,
            DiagnosticExportMode.Privacy, midnight.ToUniversalTime());
        using var zip = ZipFile.OpenRead(output);
        Assert.NotNull(zip.GetEntry($"logs/{name}"));
        Assert.Equal("2026-01-01", Detail(zip, $"logs/{name}").GetProperty("startLocalDate").GetString());
    }

    [Theory]
    [InlineData("events", "ts")]
    [InlineData("quality-baseline", "Timestamp")]
    public void 跨年时按本地时间保留两卷并排除边界外记录(string prefix, string field)
    {
        var jan1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);
        string Row(DateTime local) => JsonSerializer.Serialize(new Dictionary<string, DateTime>
            { [field] = local.ToUniversalTime() });
        var dec31 = jan1.AddDays(-1);
        Write($"{prefix}-202512.jsonl", Row(dec31.AddTicks(-1)) + "\r\n" + Row(dec31));
        Write($"{prefix}-202601.jsonl", Row(jan1) + "\n" + Row(jan1.AddDays(1)));
        var output = Path.Combine(directory, "bundle.zip");
        DiagnosticBundleExporter.ExportAt(output, new AppSettings(), directory,
            new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], jan1), 2,
            DiagnosticExportMode.Privacy, jan1.ToUniversalTime());
        using var zip = ZipFile.OpenRead(output);
        Assert.Equal(Row(dec31), Read(zip, $"logs/{prefix}-202512.jsonl").TrimEnd());
        Assert.Equal(Row(jan1), Read(zip, $"logs/{prefix}-202601.jsonl").TrimEnd());
        var manifest = JsonSerializer.Deserialize<JsonElement>(Read(zip, "manifest.json"));
        Assert.Equal("2025-12-31", manifest.GetProperty("startLocalDate").GetString());
        Assert.Equal("2026-01-01", manifest.GetProperty("endLocalDate").GetString());
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "logs")).FullName, name);
        File.WriteAllText(path, text);
        return path;
    }

    private ZipArchive Export(int days, DiagnosticExportMode mode = DiagnosticExportMode.Privacy)
    {
        var output = Path.Combine(directory, "bundle.zip");
        DiagnosticBundleExporter.Export(output, new AppSettings(), directory,
            new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], DateTimeOffset.UtcNow), days, mode);
        return ZipFile.OpenRead(output);
    }

    private static JsonElement Detail(ZipArchive zip, string path) =>
        JsonSerializer.Deserialize<JsonElement>(Read(zip, "manifest.json")).GetProperty("fileDetails")
            .EnumerateArray().Single(item => item.GetProperty("entry").GetString() == path);

    private static string Read(ZipArchive zip, string path)
    {
        using var reader = new StreamReader(zip.GetEntry(path)!.Open());
        return reader.ReadToEnd();
    }

    public void Dispose() => Directory.Delete(directory, true);
}
