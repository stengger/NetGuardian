using System.IO.Compression;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Network;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class NetworkConfigSnapshotTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ng_cfg_snap_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void 快照变更后不能覆盖或清理未经确认的对象()
    {
        var store = new NetworkConfigSnapshotStore(Path.Combine(_tempDir, "snapshots.json"));
        var other = new NetworkConfigSnapshotStore(store.Path);
        var initial = store.Load();
        var pin = MakeSnapshot("p", DateTimeOffset.UtcNow, "基准", true);
        other.SavePinnedBaseline(pin);
        Assert.Throws<SnapshotChangedException>(() => store.SavePinnedBaseline(pin with { SnapshotId = "old" }, initial));
        var expected = store.AppendHistory(pin with { SnapshotId = "h1" }, store.Load());
        other.ClearHistoryKeepPinned();
        other.AppendHistory(pin with { SnapshotId = "h2" });
        var conflict = Assert.Throws<SnapshotChangedException>(() => store.ClearHistoryKeepPinned(expected));
        Assert.Equal("h2", Assert.Single(conflict.Current.History).SnapshotId);
        Assert.Throws<SnapshotChangedException>(() => store.AppendHistory(pin, expected));
        Assert.Equal("h2", Assert.Single(store.Load().History).SnapshotId);
        Assert.Equal("p", store.ClearHistoryKeepPinned(conflict.Current).PinnedBaseline?.SnapshotId);
        Assert.Empty(other.Load().History);
    }

    [Fact]
    public void SnapshotStore_PersistsPinnedBaselineAndEnforcesHistoryLimit()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new NetworkConfigSnapshotStore(Path.Combine(_tempDir, "network-config-snapshots.json"));
        var t0 = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

        store.SavePinnedBaseline(MakeSnapshot("base-1", t0, "健康基准", isPinned: true));
        for (var i = 0; i < 14; i++)
        {
            store.AppendHistory(MakeSnapshot($"h-{i}", t0.AddMinutes(i + 1), $"历史-{i}", isPinned: false));
        }

        var loaded = store.Load();
        Assert.NotNull(loaded.PinnedBaseline);
        Assert.Equal("base-1", loaded.PinnedBaseline!.SnapshotId);
        Assert.True(loaded.PinnedBaseline.IsPinnedBaseline);
        Assert.Equal(NetworkConfigSnapshotStore.MaxHistoryCount, loaded.History.Count);
        Assert.Equal("h-13", loaded.History[0].SnapshotId);
        Assert.Equal("h-4", loaded.History[^1].SnapshotId);

        store.ClearHistoryKeepPinned();
        var afterClear = store.Load();
        Assert.NotNull(afterClear.PinnedBaseline);
        Assert.Empty(afterClear.History);
    }

    [Fact]
    public void SnapshotStore_CorruptedFile_BlocksOverwriteAndPreservesOriginalContent()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "network-config-snapshots.json");
        const string corrupted = "{ invalid json";
        File.WriteAllText(path, corrupted);

        var store = new NetworkConfigSnapshotStore(path);
        var detailed = store.LoadDetailed();
        Assert.True(detailed.FileExists);
        Assert.False(detailed.Succeeded);

        Assert.Throws<InvalidOperationException>(() =>
            store.AppendHistory(MakeSnapshot("h-new", DateTimeOffset.UtcNow, "new", isPinned: false)));
        Assert.Equal(corrupted, File.ReadAllText(path));
    }

    [Fact]
    public void DiffCalculator_DetectsEnvProxyEndpointChangeEvenWhenVariableNameUnchanged()
    {
        var baseline = MakeSnapshot("b", DateTimeOffset.UtcNow, "基线", isPinned: true) with
        {
            ProxyAndVpn = new ProxyVpnSummaryRecord(false, null, null, ["HTTPS_PROXY"], [], new Dictionary<string, string> { ["HTTPS_PROXY"] = "1111aaaa" })
        };
        var current = baseline with
        {
            SnapshotId = "c",
            ProxyAndVpn = new ProxyVpnSummaryRecord(false, null, null, ["HTTPS_PROXY"], [], new Dictionary<string, string> { ["HTTPS_PROXY"] = "2222bbbb" })
        };

        var diff = NetworkConfigDiffCalculator.Compare(baseline, current);
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldEnvProxy");
    }

    [Fact]
    public void DiffCalculator_DetectsRouteDnsProxyVpnDriverHostsPowerAndServiceChanges()
    {
        var t0 = new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);
        var baseline = MakeSnapshot("base", t0, "基线", isPinned: true);
        var current = baseline with
        {
            SnapshotId = "now",
            CapturedAtUtc = t0.AddHours(6),
            DefaultRouteAdapterName = "WireGuard-Lab",
            DefaultGateway = "10.8.0.1",
            Adapters =
            [
                new AdapterConfigRecord("WLAN", "Up", "192.168.1.1", ["8.8.8.8"], true, 1500, 35, "23.90.0.1", "2026-11-01")
            ],
            ProxyAndVpn = new ProxyVpnSummaryRecord(true, "127.0.0.1:7890", null, ["HTTPS_PROXY"], ["WireGuard-Lab"]),
            WifiTuningProperties = new Dictionary<string, string> { ["RoamingAggressiveness"] = "5. Highest" },
            Hosts = new HostsSnapshotRecord(true, 1, "bbbb2222cccc3333", [new HostsMappingRecord("api.github.com", "127.0.0.1")]),
            PowerAndServices = new PowerAndServicesRecord(1800, 3, true, [new ServiceStateRecord("WlanSvc", "Stopped", "Disabled")])
        };

        var diff = NetworkConfigDiffCalculator.Compare(baseline, current);

        Assert.True(diff.HighImpactCount >= 7);
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldDefaultRoute");
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldDnsServers");
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldProxyEnabled");
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldActiveVpns");
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldDriverVersion");
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldWifiProperty");
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldHostsMappings");
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldAcSleep");
        Assert.Contains(diff.Changes, c => c.FieldKey == "DiffFieldServiceState");
    }

    [Fact]
    public void DiffCalculator_IdenticalSnapshots_ReturnsZeroChanges()
    {
        var snap = MakeSnapshot("same", DateTimeOffset.UtcNow, "基线", isPinned: true);
        var diff = NetworkConfigDiffCalculator.Compare(snap, snap);
        Assert.Empty(diff.Changes);
    }

    [Fact]
    public void DiagnosticBundleExporter_IncludesAndRedactsConfigSnapshotsInPrivacyMode()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new NetworkConfigSnapshotStore(Path.Combine(_tempDir, "network-config-snapshots.json"));
        var snap = MakeSnapshot("base", DateTimeOffset.UtcNow, "财务部机房基准", isPinned: true) with
        {
            DefaultRouteAdapterName = "财务部专线",
            DefaultGateway = "192.168.77.1",
            Adapters =
            [
                new AdapterConfigRecord("财务部专线", "Up", "192.168.77.1", ["10.66.77.53"], true, 1500, 20, "1.0", "2026-01-01")
            ],
            ProxyAndVpn = new ProxyVpnSummaryRecord(true, "proxy.secret-lab.internal:8080", null, [], ["SecretLabVPN"]),
            Hosts = new HostsSnapshotRecord(true, 1, "abc12345", [new HostsMappingRecord("gpu-node.secret-lab.internal", "10.66.77.88")])
        };
        store.SavePinnedBaseline(snap);

        var settings = new AppSettings
        {
            CustomDiagnosticTargets =
            [
                "https://alice:DemoPassword@gpu-node.secret-lab.internal:8443/private?token=DemoSecret",
                "10.66.77.88"
            ]
        };

        var zipPath = Path.Combine(_tempDir, "privacy.zip");
        var proxy = new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], DateTimeOffset.UtcNow);
        DiagnosticBundleExporter.Export(zipPath, settings, _tempDir, proxy, recentDays: 7, mode: DiagnosticExportMode.Privacy);

        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry("diagnostics/network-config-snapshots.json");
        Assert.NotNull(entry);
        using var sr = new StreamReader(entry!.Open());
        var snapshotJson = sr.ReadToEnd();

        Assert.DoesNotContain("192.168.77.1", snapshotJson);
        Assert.DoesNotContain("10.66.77.88", snapshotJson);
        Assert.DoesNotContain("gpu-node.secret-lab.internal", snapshotJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("proxy.secret-lab.internal", snapshotJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretLabVPN", snapshotJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("财务部专线", snapshotJson);
        Assert.DoesNotContain("财务部机房基准", snapshotJson);
        Assert.Contains("Adapter-01", snapshotJson);
        Assert.Contains("Snapshot-01", snapshotJson);
        Assert.Contains("Host-", snapshotJson);
        Assert.Contains("VPN-", snapshotJson);
        Assert.Contains("IP-", snapshotJson);

        using var settingsReader = new StreamReader(archive.GetEntry("settings.redacted.json")!.Open());
        var settingsJson = settingsReader.ReadToEnd();
        Assert.DoesNotContain("gpu-node.secret-lab.internal", settingsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice", settingsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DemoPassword", settingsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DemoSecret", settingsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/private", settingsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.66.77.88", settingsJson);
        Assert.Contains("https://Host-01:8443", settingsJson);
        // 确认跨文件一致匿名化：settings 与 snapshots 中对同一域名使用相同代号 Host-01。
        Assert.Contains("\"hostname\": \"Host-01\"", snapshotJson);
    }

    private static NetworkConfigSnapshot MakeSnapshot(string id, DateTimeOffset at, string label, bool isPinned) =>
        new(
            SchemaVersion: 1,
            SnapshotId: id,
            CapturedAtUtc: at,
            Label: label,
            IsPinnedBaseline: isPinned,
            DefaultRouteAdapterName: "WLAN",
            DefaultGateway: "192.168.1.1",
            Adapters:
            [
                new AdapterConfigRecord("WLAN", "Up", "192.168.1.1", ["223.5.5.5"], true, 1500, 35, "23.60.0.1", "2026-06-01")
            ],
            ProxyAndVpn: new ProxyVpnSummaryRecord(false, null, null, [], []),
            WifiTuningProperties: new Dictionary<string, string> { ["RoamingAggressiveness"] = "3. Medium" },
            Hosts: new HostsSnapshotRecord(true, 0, "aaaa1111bbbb2222", []),
            PowerAndServices: new PowerAndServicesRecord(0, 0, false, [new ServiceStateRecord("WlanSvc", "Running", "Auto")]));
}
