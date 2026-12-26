using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Settings;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class WifiDirectConnectTests
{
    [Theory]
    [InlineData("Open", false, WifiAuthKind.Open)]
    [InlineData("开放", false, WifiAuthKind.Open)]
    [InlineData("开放式", null, WifiAuthKind.Open)]
    [InlineData("None", null, WifiAuthKind.Open)]
    [InlineData("", false, WifiAuthKind.Open)]
    [InlineData("WPA-PSK", true, WifiAuthKind.WpaPersonal)]
    [InlineData("WPA-Personal", true, WifiAuthKind.WpaPersonal)]
    [InlineData("WPA2-PSK", true, WifiAuthKind.Wpa2Personal)]
    [InlineData("WPA2-Personal", true, WifiAuthKind.Wpa2Personal)]
    [InlineData("WPA3-SAE", true, WifiAuthKind.Wpa3Personal)]
    [InlineData("WPA3-Personal", true, WifiAuthKind.Wpa3Personal)]
    [InlineData("WPA", true, WifiAuthKind.Unsupported)]
    [InlineData("WPA2", true, WifiAuthKind.Unsupported)]
    [InlineData("WPA3", true, WifiAuthKind.Unsupported)]
    [InlineData("WPA2-Enterprise", true, WifiAuthKind.Unsupported)]
    [InlineData("WPA3-Enterprise", true, WifiAuthKind.Unsupported)]
    [InlineData("802.1X", true, WifiAuthKind.Unsupported)]
    [InlineData("OWE", true, WifiAuthKind.Unsupported)]
    [InlineData("Enhanced Open", true, WifiAuthKind.Unsupported)]
    [InlineData("Enhanced Open", false, WifiAuthKind.Unsupported)]
    [InlineData("增强型开放式", true, WifiAuthKind.Unsupported)]
    [InlineData("WEP", true, WifiAuthKind.Unsupported)]
    [InlineData("Open", true, WifiAuthKind.Unsupported)]
    [InlineData("UnknownCustomAuth", true, WifiAuthKind.Unsupported)]
    public void 认证分类准确识别开放个人与不支持类型(string auth, bool? isSecure, WifiAuthKind expected)
    {
        Assert.Equal(expected, WifiAuthenticationPolicy.Classify(auth, isSecure));
    }

    [Fact]
    public void 配置XML构造与密码校验统一拒绝纯空白与不支持认证()
    {
        var wpa3 = NetshWifiClient.BuildWlanProfileXml("Home-6G", "Home-6G", "pass word 123", "WPA3-SAE", automatic: false);
        Assert.Contains("<authentication>WPA3SAE</authentication>", wpa3);
        Assert.Contains("<encryption>AES</encryption>", wpa3);
        Assert.Contains("<connectionMode>manual</connectionMode>", wpa3);

        var wpa1 = NetshWifiClient.BuildWlanProfileXml("OldAp", "OldAp", "secret123", "WPA-PSK", automatic: false);
        Assert.Contains("<authentication>WPAPSK</authentication>", wpa1);

        var open = NetshWifiClient.BuildWlanProfileXml("Cafe", "Cafe", null, "Open", automatic: false);
        Assert.Contains("<authentication>open</authentication>", open);
        Assert.Contains("<encryption>none</encryption>", open);

        // 加密网络纯空格密码必须抛 ArgumentException，绝不静默写成开放配置。
        Assert.False(WifiAuthenticationPolicy.IsPasswordValid(WifiAuthKind.Wpa2Personal, "   "));
        Assert.Throws<ArgumentException>(() => NetshWifiClient.BuildWlanProfileXml("Office", "Office", "   ", "WPA2-PSK"));
        Assert.Throws<ArgumentException>(() => NetshWifiClient.BuildWlanProfileXml("Office", "Office", "", "WPA3-SAE"));

        // 开放网络提供密码时拒绝静默丢弃密码。
        Assert.Throws<ArgumentException>(() => NetshWifiClient.BuildWlanProfileXml("Cafe", "Cafe", "secret", "Open"));

        // 企业网与 OWE 禁止静默降级成 WPA2PSK 或 open。
        Assert.Throws<NotSupportedException>(() => NetshWifiClient.BuildWlanProfileXml("Corp", "Corp", "secret", "WPA2-Enterprise"));
        Assert.Throws<NotSupportedException>(() => NetshWifiClient.BuildWlanProfileXml("Corp", "Corp", "secret", "WPA2"));
        Assert.Throws<NotSupportedException>(() => NetshWifiClient.BuildWlanProfileXml("Pub", "Pub", null, "Enhanced Open"));
        Assert.Throws<NotSupportedException>(() => NetshWifiClient.BuildWlanProfileXml("Pub", "Pub", null, "OWE"));
    }

    [Fact]
    public async Task 枚举系统配置失败时中止直连且不写入不删除任何配置()
    {
        var wifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(false, [], "WlanGetProfileList 失败")
        };
        var tx = CreateTransaction(wifi);
        var settings = new AppSettings();

        var result = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("Cafe", "Open", false, null, false, false, null, false),
            settings, [], _ => throw new InvalidOperationException("不应写盘"),
            (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(result.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.InventoryUnavailable, result.FailureKind);
        Assert.Empty(wifi.SavedTempCalls);
        Assert.Empty(wifi.SavedFinalCalls);
        Assert.Empty(wifi.ExactDeletedHandles);
    }

    [Fact]
    public async Task 开放热点遇到既有系统开放配置直接复用且不覆盖并写入排除集阻断后续导入与重连()
    {
        var existingGuid = Guid.NewGuid();
        var wifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("CampusFree", "CampusFree", "Open", false)]),
            InterfaceGuid = existingGuid
        };
        wifi.ExistingWindowsProfiles["CampusFree"] = ("CampusFree", "Open", false);
        var tx = CreateTransaction(wifi);
        var settings = new AppSettings();
        AppSettings? savedToDisk = null;

        var result = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("CampusFree", "Open", false, null, AddToRecoveryList: false,
                ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
            settings, [], snapshot => savedToDisk = snapshot,
            (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(result.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.None, result.FailureKind);
        Assert.False(result.TouchedWindowsProfile);
        Assert.Empty(wifi.SavedTempCalls);
        Assert.Empty(wifi.SavedFinalCalls);
        Assert.Empty(wifi.ExactDeletedHandles);
        Assert.NotNull(savedToDisk);
        Assert.Contains("CampusFree", savedToDisk!.ExcludedWifiSsids);
        Assert.Empty(savedToDisk.Profiles);

        // 验证下次扫描导入不会把该仅手动直连热点自动塞回右侧恢复列表。
        var importResult = SavedWifiProfileImporter.Apply(savedToDisk, wifi.InventoryResult, "CampusFree");
        Assert.Equal(0, importResult.AddedCount);
        Assert.Empty(savedToDisk.Profiles);

        // 验证后台监控引擎在断网恢复时不会断开重连该仅手动直连热点。
        var offlineTester = new FakeDirectConnectivityTester { NextReport = new ConnectivityReport { State = NetworkState.Disconnected } };
        var monitorPolicy = new MonitorPolicy
        {
            CheckIntervalSeconds = 3600,
            ConsecutiveFailuresBeforeRecovery = 1,
            EnableCurrentWifiReconnect = true,
            EnableAutoSwitch = false,
            EnableDnsFlush = false,
            EnableWifiAdapterAutoEnable = false
        };
        using var engine = new MonitoringEngine(
            wifi,
            offlineTester,
            new FakeCommandRunner(),
            () => monitorPolicy,
            () => savedToDisk.Profiles,
            isExcluded: ssid => savedToDisk.ExcludedWifiSsids.Any(item => RecoveryPlanner.SsidEquals(item, ssid)))
        {
            SsidPollInterval = TimeSpan.Zero,
            WifiRestoreTimeout = TimeSpan.FromMilliseconds(100)
        };
        engine.Start();
        await engine.CheckNowAsync();
        engine.Stop();
        Assert.Equal(0, wifi.DisconnectCalls);
    }

    [Fact]
    public async Task 开放热点遇到系统已有同名加密配置时拒绝覆盖()
    {
        var wifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Office", "Office", "WPA2-Personal", true)])
        };
        var tx = CreateTransaction(wifi);

        var result = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("Office", "Open", false, null, false, false, null, false),
            new AppSettings(), [], _ => { }, (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(result.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.ExistingSecurityMismatch, result.FailureKind);
        Assert.Empty(wifi.SavedTempCalls);
        Assert.Empty(wifi.SavedFinalCalls);
    }

    [Fact]
    public async Task 同名不同SSID冲突时使用唯一正式配置名禁止覆盖且不触发通配删除()
    {
        var adapterGuid = Guid.NewGuid();
        var wifi = new FakeDirectWifiClient
        {
            InterfaceGuid = adapterGuid,
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Guest*5G", "OtherDifferentSsid", "WPA2-Personal", true)])
        };
        wifi.ExistingWindowsProfiles["Guest*5G"] = ("OtherDifferentSsid", "WPA2-Personal", true);
        var tx = CreateTransaction(wifi);
        AppSettings? savedSnapshot = null;

        var result = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("Guest*5G", "WPA2-PSK", true, "secret-pass", AddToRecoveryList: false,
                ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
            new AppSettings(), [], snapshot => savedSnapshot = snapshot, (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(result.Connected);
        Assert.NotEqual("Guest*5G", result.CommittedProfileName);
        Assert.Equal("Guest*5G (1)", result.CommittedProfileName);
        // 既有同名不同 SSID 配置完全未被覆盖或删除。
        Assert.Equal("OtherDifferentSsid", wifi.ExistingWindowsProfiles["Guest*5G"].Ssid);
        // 临时验证配置通过精确接口句柄被清理。
        var deletedTemp = Assert.Single(wifi.ExactDeletedHandles);
        Assert.Equal(adapterGuid, deletedTemp.InterfaceGuid);
        Assert.StartsWith("NetGuardian-Verify-", deletedTemp.ProfileName, StringComparison.Ordinal);
        Assert.Contains("Guest*5G", savedSnapshot!.ExcludedWifiSsids);
    }

    [Fact]
    public async Task 连接失败取消异常及删除失败均在finally精确清理并记录警告不吞错()
    {
        var adapterGuid = Guid.NewGuid();
        // 1. 含通配符 SSID 密码错误：仅精确删除临时配置，绝不调用 netsh 通配删除，绝不写 automatic=true。
        var wifi = new FakeDirectWifiClient
        {
            InterfaceGuid = adapterGuid,
            RejectConnect = true,
            DeleteExactShouldFail = true
        };
        var tx = CreateTransaction(wifi);
        var failed = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("Cafe*Free", "WPA2-PSK", true, "wrong-pass", AddToRecoveryList: true,
                ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
            new AppSettings(), [], _ => throw new InvalidOperationException("不应写盘"), (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(failed.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.ConnectionFailed, failed.FailureKind);
        Assert.Empty(wifi.SavedFinalCalls); // 验证通过前绝未写入 automatic=true 的正式配置
        var attemptedDelete = Assert.Single(wifi.ExactDeletedHandles);
        Assert.Equal(adapterGuid, attemptedDelete.InterfaceGuid);
        Assert.StartsWith("NetGuardian-Verify-", attemptedDelete.ProfileName);
        Assert.NotEmpty(failed.CleanupWarnings!); // 删除失败必须上报警告而非空 catch 吞掉

        // 2. 写入临时配置后外部取消令牌触发：finally 仍使用独立令牌完成清理。
        using var cts = new CancellationTokenSource();
        var cancelWifi = new FakeDirectWifiClient
        {
            InterfaceGuid = adapterGuid,
            OnConnectProfile = (_, _) => { cts.Cancel(); throw new OperationCanceledException(cts.Token); }
        };
        var cancelTx = CreateTransaction(cancelWifi);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTx.ExecuteAsync(
            new WifiDirectConnectRequest("Lab-5G", "WPA3-SAE", true, "secret-pass", AddToRecoveryList: true,
                ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
            new AppSettings(), [], _ => { }, (_, _) => Task.FromResult(true), cts.Token));
        var cleanedAfterCancel = Assert.Single(cancelWifi.ExactDeletedHandles);
        Assert.StartsWith("NetGuardian-Verify-", cleanedAfterCancel.ProfileName);
        Assert.Empty(cancelWifi.SavedFinalCalls);

        // 3. 正式配置已写入后二次关联失败：新建的正式配置也一并精确清理。
        var secondConnectFails = new FakeDirectWifiClient
        {
            InterfaceGuid = adapterGuid,
            FailConnectAttemptNumber = 2
        };
        var secondTx = CreateTransaction(secondConnectFails);
        var secondResult = await secondTx.ExecuteAsync(
            new WifiDirectConnectRequest("Lab-5G", "WPA2-PSK", true, "good-pass", AddToRecoveryList: false,
                ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
            new AppSettings(), [], _ => throw new InvalidOperationException("不应写盘"), (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(secondResult.Connected);
        Assert.Equal(2, secondConnectFails.ExactDeletedHandles.Count);
        Assert.Contains(secondConnectFails.ExactDeletedHandles, h => h.ProfileName == "Lab-5G" && h.InterfaceGuid == adapterGuid);
    }

    [Fact]
    public async Task 当前已连同名热点输入错误新密码时强制断连复验且不覆盖既有系统配置()
    {
        var wifi = new FakeDirectWifiClient
        {
            CurrentSsid = "Office-5G",
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Office-5G", "Office-5G", "WPA2-Personal", true)]),
            RejectTempConnect = true
        };
        wifi.ExistingWindowsProfiles["Office-5G"] = ("Office-5G", "WPA2-Personal", true);
        var confirmCalls = 0;
        var tx = CreateTransaction(wifi);
        var existingProfile = new WifiProfile { Ssid = "Office-5G", CredentialSaved = false, Security = "WPA2-Personal", Enabled = true, AutoConnect = true };

        var result = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("Office-5G", "WPA2-Personal", true, "wrong-new-pass", AddToRecoveryList: false,
                ExistingInRecoveryList: true, ExistingProfileName: "Office-5G", ExistingParticipatesInRecovery: true),
            new AppSettings(), [existingProfile], _ => throw new InvalidOperationException("验证失败不应写盘"),
            (_, _) => { confirmCalls++; return Task.FromResult(true); }, CancellationToken.None);

        Assert.Equal(1, confirmCalls);
        Assert.True(wifi.DisconnectCalls >= 1);
        Assert.False(result.Connected);
        Assert.False(existingProfile.CredentialSaved);
        Assert.Empty(wifi.SavedFinalCalls); // 既有配置未被覆盖
        Assert.Contains(wifi.ConnectedProfiles, p => p.StartsWith("NetGuardian-Verify-")); // 确实验证了临时配置而非蹭旧连接

        // 用户拒绝确认时，不触发断开也不写入任何配置。
        var declineWifi = new FakeDirectWifiClient
        {
            CurrentSsid = "Office-5G",
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Office-5G", "Office-5G", "WPA2-Personal", true)])
        };
        var declineResult = await CreateTransaction(declineWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Office-5G", "WPA2-Personal", true, "new-pass", false, true, "Office-5G", true),
            new AppSettings(), [existingProfile], _ => { }, (_, _) => Task.FromResult(false), CancellationToken.None);

        Assert.Equal(WifiDirectConnectFailureKind.CancelledByUser, declineResult.FailureKind);
        Assert.Equal(0, declineWifi.DisconnectCalls);
        Assert.Empty(declineWifi.SavedTempCalls);
    }

    [Fact]
    public async Task 本地写盘失败时区分已连接与设置失败并把新建自动连接降回手动模式()
    {
        var wifi = new FakeDirectWifiClient();
        var tx = CreateTransaction(wifi);
        var settings = new AppSettings();
        var profiles = new List<WifiProfile>();

        var result = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("NewHome", "WPA3-SAE", true, "strong-pass", AddToRecoveryList: true,
                ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
            settings, profiles,
            _ => throw new IOException("磁盘空间不足"),
            (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(result.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.LocalSettingsSaveFailed, result.FailureKind);
        Assert.Null(result.SavedSettingsSnapshot);
        Assert.Empty(profiles); // 内存未污染
        // 首次正式保存为 automatic=true，写盘失败后补偿回 automatic=false
        Assert.Equal(2, wifi.SavedFinalCalls.Count);
        Assert.True(wifi.SavedFinalCalls[0].Automatic);
        Assert.False(wifi.SavedFinalCalls[1].Automatic);
    }

    [Fact]
    public async Task 弹窗期间后台导入新增禁用配置且用户勾选加入恢复列表时提交一致的自动连接模式()
    {
        var wifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Guest-5G", "Guest-5G", "WPA2-Personal", false)])
        };
        wifi.ExistingWindowsProfiles["Guest-5G"] = ("Guest-5G", "WPA2-Personal", false);
        var importedDisabled = new WifiProfile
        {
            Ssid = "Guest-5G",
            WindowsProfileName = "Guest-5G",
            Security = "WPA2-Personal",
            CredentialSaved = false,
            Enabled = false,
            AutoConnect = false,
            WindowsAutoConnect = false
        };
        AppSettings? saved = null;
        var result = await CreateTransaction(wifi).ExecuteAsync(
            new WifiDirectConnectRequest("Guest-5G", "WPA2-PSK", true, "good-pass", AddToRecoveryList: true,
                ExistingInRecoveryList: true, ExistingProfileName: "Guest-5G", ExistingParticipatesInRecovery: false),
            new AppSettings(), [importedDisabled], s => saved = s, (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(result.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.None, result.FailureKind);
        Assert.True(result.CommittedWindowsAutoConnect);
        var finalCall = Assert.Single(wifi.SavedFinalCalls);
        Assert.True(finalCall.Automatic);
        var persisted = Assert.Single(saved!.Profiles, p => p.Ssid == "Guest-5G");
        Assert.True(persisted.ParticipatesInRecovery);
        Assert.True(persisted.WindowsAutoConnect);
    }

    [Fact]
    public async Task 不支持的安全类型与纯空白密码在直连入口即被拦截不触碰系统配置()
    {
        var wifi = new FakeDirectWifiClient();
        var tx = CreateTransaction(wifi);

        var enterprise = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("Corp-8021X", "WPA2-Enterprise", true, "secret", false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.False(enterprise.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.UnsupportedSecurity, enterprise.FailureKind);

        var owe = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("Pub-OWE", "Enhanced Open", true, null, false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.False(owe.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.UnsupportedSecurity, owe.FailureKind);

        var blank = await tx.ExecuteAsync(
            new WifiDirectConnectRequest("Home", "WPA2-PSK", true, "   ", false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.False(blank.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.InvalidPassword, blank.FailureKind);

        Assert.Empty(wifi.SavedTempCalls);
        Assert.Empty(wifi.SavedFinalCalls);
    }

    [Fact]
    public async Task 覆盖既有系统配置后二次连接失败自动按备份还原原配置且禁止覆盖企业网配置()
    {
        // 1. 既有企业网配置禁止被同名个人热点直连覆盖
        var corpWifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("CorpWifi", "CorpWifi", "WPA2-Enterprise", true)])
        };
        var corpResult = await CreateTransaction(corpWifi).ExecuteAsync(
            new WifiDirectConnectRequest("CorpWifi", "WPA2-PSK", true, "secret-pass", false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.False(corpResult.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.ExistingSecurityMismatch, corpResult.FailureKind);
        Assert.Empty(corpWifi.SavedTempCalls);
        Assert.Empty(corpWifi.SavedFinalCalls);

        // 2. 既有个人配置覆盖后二次关联失败：还原覆盖前的原配置备份且绝不删除既有配置
        var wifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Home-5G", "Home-5G", "WPA2-Personal", true)]),
            FailConnectAttemptNumber = 2
        };
        wifi.ExistingWindowsProfiles["Home-5G"] = ("Home-5G", "WPA2-Personal", true);
        var result = await CreateTransaction(wifi).ExecuteAsync(
            new WifiDirectConnectRequest("Home-5G", "WPA2-PSK", true, "new-pass", false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(result.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.ConnectionFailed, result.FailureKind);
        // 仅删除临时验证配置，绝不删除既有 Home-5G；并通过 RestoreProfileBackupAsync 还原备份。
        Assert.Single(wifi.ExactDeletedHandles);
        Assert.StartsWith("NetGuardian-Verify-", wifi.ExactDeletedHandles[0].ProfileName);
        var restored = Assert.Single(wifi.RestoredBackups);
        Assert.Equal("Home-5G", restored.ProfileName);
        Assert.Equal("Home-5G", restored.Ssid);
        Assert.True(restored.OriginalAutoConnect);
    }

    [Fact]
    public async Task 取消叠加清理失败时告警回调在异常抛出前已记录警告()
    {
        using var cts = new CancellationTokenSource();
        var observedWarnings = new List<string>();
        var wifi = new FakeDirectWifiClient
        {
            DeleteExactShouldFail = true,
            OnConnectProfile = (_, _) => { cts.Cancel(); throw new OperationCanceledException(cts.Token); }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateTransaction(wifi).ExecuteAsync(
            new WifiDirectConnectRequest("Lab-5G", "WPA2-PSK", true, "secret-pass", false, false, null, false),
            new AppSettings(), [], _ => { }, (_, _) => Task.FromResult(true), cts.Token,
            onWarning: observedWarnings.Add));

        Assert.NotEmpty(observedWarnings);
        Assert.Contains(observedWarnings, w => w.Contains("NetGuardian-Verify-"));
    }

    [Fact]
    public async Task 同SSID断开失败或未确认断开时中止凭据验证不蹭旧连接()
    {
        var wifi = new FakeDirectWifiClient
        {
            CurrentSsid = "Office-5G",
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Office-5G", "Office-5G", "WPA2-Personal", true)]),
            KeepConnectedAfterDisconnect = true
        };
        wifi.ExistingWindowsProfiles["Office-5G"] = ("Office-5G", "WPA2-Personal", true);

        var result = await CreateTransaction(wifi).ExecuteAsync(
            new WifiDirectConnectRequest("Office-5G", "WPA2-PSK", true, "new-pass", false, true, "Office-5G", true),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(result.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.ConnectionFailed, result.FailureKind);
        Assert.Contains("断开", result.Error);
        // 绝不向临时配置发起验证连接（允许 finally 向原网络发起恢复请求）。
        Assert.DoesNotContain(wifi.ConnectedProfiles, p => p.StartsWith("NetGuardian-Verify-"));
        Assert.Empty(wifi.SavedFinalCalls);
        Assert.Single(wifi.ExactDeletedHandles);
    }

    [Fact]
    public async Task 直连保存快照保留无法解密的告警密文并保留其他条目的Windows模式提示()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"ng-direct-secret-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(tempFile);
            var settings = new AppSettings();
            settings.Notifications.Enabled = true;
            settings.Notifications.WebhookUrl = "";
            settings.Notifications.WebhookSecretUnreadable = true;
            settings.Notifications.PreservedProtectedWebhookUrl = "dpapi:unreadable-preserved-blob-v1";

            var profileA = new WifiProfile
            {
                Ssid = "Unrelated-A",
                Security = "WPA2-Personal",
                CredentialSaved = true,
                Enabled = false,
                AutoConnect = false,
                WindowsAutoConnect = true // 存在模式冲突
            };
            Assert.True(profileA.HasModeConflict);

            var wifi = new FakeDirectWifiClient();
            var result = await CreateTransaction(wifi).ExecuteAsync(
                new WifiDirectConnectRequest("Target-B", "Open", false, null, AddToRecoveryList: false,
                    ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
                settings, [profileA], snapshot => store.Save(snapshot), (_, _) => Task.FromResult(true), CancellationToken.None);

            Assert.True(result.Connected);
            Assert.NotNull(result.SavedSettingsSnapshot);
            // 快照保留了不可解密告警密文与 profileA 的 WindowsAutoConnect
            Assert.True(result.SavedSettingsSnapshot!.Notifications.WebhookSecretUnreadable);
            Assert.Equal("dpapi:unreadable-preserved-blob-v1", result.SavedSettingsSnapshot.Notifications.PreservedProtectedWebhookUrl);
            var snapshotA = Assert.Single(result.SavedSettingsSnapshot.Profiles, p => p.Ssid == "Unrelated-A");
            Assert.True(snapshotA.WindowsAutoConnect);
            Assert.True(snapshotA.HasModeConflict);

            // 磁盘文件内容必须完整保留原始 DPAPI 密文，不被空字符串覆盖。
            var diskJson = await File.ReadAllTextAsync(tempFile);
            Assert.Contains("dpapi:unreadable-preserved-blob-v1", diskJson);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(tempFile + ".bak")) File.Delete(tempFile + ".bak");
        }
    }

    [Fact]
    public async Task 各类写盘失败组合按原模式补偿并返回真实CommittedWindowsAutoConnect且提示排除项风险()
    {
        // 组合 A：弹窗期间后台导入禁用条目（Windows 原为 manual），用户勾选加入恢复列表后写盘失败 -> 降回 manual
        var wifiA = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Guest-A", "Guest-A", "WPA2-Personal", false)])
        };
        wifiA.ExistingWindowsProfiles["Guest-A"] = ("Guest-A", "WPA2-Personal", false);
        var importedDisabled = new WifiProfile { Ssid = "Guest-A", WindowsProfileName = "Guest-A", CredentialSaved = false, Enabled = false, AutoConnect = false, WindowsAutoConnect = false };
        var resA = await CreateTransaction(wifiA).ExecuteAsync(
            new WifiDirectConnectRequest("Guest-A", "WPA2-PSK", true, "pass123", AddToRecoveryList: true,
                ExistingInRecoveryList: true, ExistingProfileName: "Guest-A", ExistingParticipatesInRecovery: false),
            new AppSettings(), [importedDisabled], _ => throw new IOException("写盘失败"), (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(resA.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.LocalSettingsSaveFailed, resA.FailureKind);
        Assert.False(resA.CommittedWindowsAutoConnect);
        Assert.Equal(2, wifiA.SavedFinalCalls.Count);
        Assert.True(wifiA.SavedFinalCalls[0].Automatic);
        Assert.False(wifiA.SavedFinalCalls[1].Automatic);

        // 组合 B：Windows 原模式为 auto，用户未勾选加入（写成 manual）后写盘失败 -> 恢复原 auto 并提示排除项未落盘
        var wifiB = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Guest-B", "Guest-B", "WPA2-Personal", true)])
        };
        wifiB.ExistingWindowsProfiles["Guest-B"] = ("Guest-B", "WPA2-Personal", true);
        var warningsB = new List<string>();
        var resB = await CreateTransaction(wifiB).ExecuteAsync(
            new WifiDirectConnectRequest("Guest-B", "WPA2-PSK", true, "pass123", AddToRecoveryList: false,
                ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
            new AppSettings(), [], _ => throw new IOException("写盘失败"), (_, _) => Task.FromResult(true), CancellationToken.None,
            onWarning: warningsB.Add);

        Assert.True(resB.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.LocalSettingsSaveFailed, resB.FailureKind);
        Assert.True(resB.CommittedWindowsAutoConnect);
        Assert.Equal(2, wifiB.SavedFinalCalls.Count);
        Assert.False(wifiB.SavedFinalCalls[0].Automatic);
        Assert.True(wifiB.SavedFinalCalls[1].Automatic);
        Assert.Contains(warningsB, w => w.Contains("排除列表"));
    }

    [Fact]
    public async Task 严格限定临时验证配置名称格式且正式配置避开临时命名空间并校验Netsh加密字段()
    {
        Assert.True(SavedWifiProfileImporter.IsTemporaryVerifyProfileName($"NetGuardian-Verify-{Guid.NewGuid():N}"));
        Assert.False(SavedWifiProfileImporter.IsTemporaryVerifyProfileName("NetGuardian-Verify-Lab"));
        Assert.False(SavedWifiProfileImporter.IsTemporaryVerifyProfileName("NetGuardian-Verify-12345"));

        // 真实 SSID 恰好以 NetGuardian-Verify- 开头时，正式配置名避开临时前缀避免启动清理误删。
        var wifi = new FakeDirectWifiClient();
        var result = await CreateTransaction(wifi).ExecuteAsync(
            new WifiDirectConnectRequest("NetGuardian-Verify-Lab", "Open", false, null, false, false, null, false),
            new AppSettings(), [], _ => { }, (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(result.Connected);
        Assert.False(result.CommittedProfileName!.StartsWith("NetGuardian-Verify-", StringComparison.OrdinalIgnoreCase));

        // netsh 解析 Open + WEP 必须识别为 IsSecure = true，绝不误判为无密码开放网络。
        const string netshOutput = """
            SSID 1 : Legacy-WEP
                Network type            : Infrastructure
                Authentication          : Open
                Encryption              : WEP
                BSSID 1                 : 00:11:22:33:44:55
                     Signal             : 78%

            SSID 2 : True-Open
                Network type            : Infrastructure
                Authentication          : Open
                Encryption              : None
                BSSID 1                 : 00:11:22:33:44:66
                     Signal             : 65%
            """;
        var parsed = NetshWifiClient.ParseScanOutput(netshOutput);
        Assert.True(Assert.Single(parsed, n => n.Ssid == "Legacy-WEP").IsSecure);
        Assert.False(Assert.Single(parsed, n => n.Ssid == "True-Open").IsSecure);
    }

    [Fact]
    public async Task 原生XML安全解析拦截Open加WEP与8021X且复用未知模式不误报为手动()
    {
        const string openWepXml = """
            <?xml version="1.0"?>
            <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
                <name>Legacy-WEP</name>
                <SSIDConfig><SSID><name>Legacy-WEP</name></SSID></SSIDConfig>
                <connectionMode>manual</connectionMode>
                <MSM><security><authEncryption><authentication>open</authentication><encryption>WEP</encryption><useOneX>false</useOneX></authEncryption></security></MSM>
            </WLANProfile>
            """;
        const string openOneXXml = """
            <?xml version="1.0"?>
            <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
                <name>Campus-1X</name>
                <SSIDConfig><SSID><name>Campus-1X</name></SSID></SSIDConfig>
                <connectionMode>auto</connectionMode>
                <MSM><security><authEncryption><authentication>open</authentication><encryption>none</encryption><useOneX>true</useOneX></authEncryption></security></MSM>
            </WLANProfile>
            """;

        var wepProfile = NativeWifiScanner.ParseProfileXml("Legacy-WEP", openWepXml);
        var oneXProfile = NativeWifiScanner.ParseProfileXml("Campus-1X", openOneXXml);
        Assert.NotNull(wepProfile);
        Assert.NotNull(oneXProfile);
        Assert.Equal(WifiAuthKind.Unsupported, WifiAuthenticationPolicy.Classify(wepProfile!.Authentication));
        Assert.Equal(WifiAuthKind.Unsupported, WifiAuthenticationPolicy.Classify(oneXProfile!.Authentication));

        // 既有 Open+WEP 配置既不能被开放直连复用，也不能被个人加密直连覆盖。
        var wepWifi = new FakeDirectWifiClient { InventoryResult = new SavedWifiProfileInventory(true, [wepProfile]) };
        var wepOpenAttempt = await CreateTransaction(wepWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Legacy-WEP", "Open", false, null, false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.Equal(WifiDirectConnectFailureKind.ExistingSecurityMismatch, wepOpenAttempt.FailureKind);

        var oneXWifi = new FakeDirectWifiClient { InventoryResult = new SavedWifiProfileInventory(true, [oneXProfile]) };
        var oneXOverwriteAttempt = await CreateTransaction(oneXWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Campus-1X", "WPA2-PSK", true, "secret123", false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.Equal(WifiDirectConnectFailureKind.ExistingSecurityMismatch, oneXOverwriteAttempt.FailureKind);

        // 复用既有开放配置但系统 AutoConnect 为 null（如 netsh 回退）时保持 null 不误报 false。
        var unknownAutoWifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("CafeOpen", "CafeOpen", "Open", AutoConnect: null)])
        };
        var reuseRes = await CreateTransaction(unknownAutoWifi).ExecuteAsync(
            new WifiDirectConnectRequest("CafeOpen", "Open", false, null, false, false, null, false),
            new AppSettings(), [], _ => { }, (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.True(reuseRes.Connected);
        Assert.Null(reuseRes.CommittedWindowsAutoConnect);
    }

    [Fact]
    public async Task 连接状态查询失败时中止验证不误判已断开且多网卡固定原接口与新建排除项写盘失败告警()
    {
        // 1. 起始读取连接状态失败时直接中止，不跳过同名确认。
        var unreadableStartWifi = new FakeDirectWifiClient { ConnectionReadFails = true };
        var unreadableRes = await CreateTransaction(unreadableStartWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Office", "WPA2-PSK", true, "secret123", false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.False(unreadableRes.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.ConnectionFailed, unreadableRes.FailureKind);
        Assert.Empty(unreadableStartWifi.SavedTempCalls);

        // 2. 同 SSID 断开后查询连接状态失败时，不能把 ReadSucceeded=false 当成已断开。
        var unreadableAfterDisconnectWifi = new FakeDirectWifiClient
        {
            CurrentSsid = "Office",
            FailConnectionReadAfterDisconnect = true,
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Office", "Office", "WPA2-Personal", true)])
        };
        unreadableAfterDisconnectWifi.ExistingWindowsProfiles["Office"] = ("Office", "WPA2-Personal", true);
        var waitFailRes = await CreateTransaction(unreadableAfterDisconnectWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Office", "WPA2-PSK", true, "new-pass", false, true, "Office", true),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.False(waitFailRes.Connected);
        Assert.Contains("断开", waitFailRes.Error);
        Assert.DoesNotContain(unreadableAfterDisconnectWifi.ConnectedProfiles, p => p.StartsWith("NetGuardian-Verify-"));

        // 3. 多网卡更新既有配置时，临时验证与正式提交都固定到既有配置所属 InterfaceGuid；且新建手动排除项写盘失败给出警告。
        var secondAdapterGuid = Guid.NewGuid();
        var pinnedWifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Dual-AP", "Dual-AP", "WPA2-Personal", false, secondAdapterGuid)])
        };
        pinnedWifi.ExistingWindowsProfiles["Dual-AP"] = ("Dual-AP", "WPA2-Personal", false);
        var pinnedRes = await CreateTransaction(pinnedWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Dual-AP", "WPA2-PSK", true, "new-pass", false, false, null, false),
            new AppSettings(), [], _ => { }, (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.True(pinnedRes.Connected);
        Assert.Equal(secondAdapterGuid, Assert.Single(pinnedWifi.ExactDeletedHandles).InterfaceGuid);

        var newManualWarnings = new List<string>();
        var newManualWifi = new FakeDirectWifiClient();
        var newManualRes = await CreateTransaction(newManualWifi).ExecuteAsync(
            new WifiDirectConnectRequest("BrandNewOpen", "Open", false, null, AddToRecoveryList: false,
                ExistingInRecoveryList: false, ExistingProfileName: null, ExistingParticipatesInRecovery: false),
            new AppSettings(), [], _ => throw new IOException("写盘失败"), (_, _) => Task.FromResult(true), CancellationToken.None,
            onWarning: newManualWarnings.Add);
        Assert.True(newManualRes.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.LocalSettingsSaveFailed, newManualRes.FailureKind);
        Assert.False(newManualRes.CommittedWindowsAutoConnect);
        Assert.Contains(newManualWarnings, w => w.Contains("排除列表"));
    }

    [Fact]
    public async Task Netsh配置回退解析结合加密与8021X并在安全信息不明确时拒绝复用为开放配置()
    {
        const string wepEn = """
            Profile Legacy-WEP on interface Wi-Fi:
                Authentication         : Open
                Cipher                 : WEP
                Security key           : Present
            """;
        const string openMissingCipher = """
            Profile MysteryOpen on interface Wi-Fi:
                Authentication         : Open
            """;
        const string openOneX = """
            Profile CorpOpen on interface Wi-Fi:
                Authentication         : Open
                Cipher                 : None
                802.1X                 : Enabled
            """;
        const string trueOpenZh = """
            接口 Wi-Fi 上的配置文件 Cafe:
                身份验证               : 开放式
                密码                   : 无
                安全密钥               : 不存在
            """;
        const string wepZh = """
            接口 Wi-Fi 上的配置文件 OldWep:
                身份验证               : 开放式
                密码                   : WEP
                安全密钥               : 存在
            """;

        var wepEnAuth = NetshWifiClient.ParseSavedProfileAuthentication(wepEn);
        var missingCipherAuth = NetshWifiClient.ParseSavedProfileAuthentication(openMissingCipher);
        var oneXAuth = NetshWifiClient.ParseSavedProfileAuthentication(openOneX);
        var trueOpenAuth = NetshWifiClient.ParseSavedProfileAuthentication(trueOpenZh);
        var wepZhAuth = NetshWifiClient.ParseSavedProfileAuthentication(wepZh);

        Assert.Equal(WifiAuthKind.Unsupported, WifiAuthenticationPolicy.Classify(wepEnAuth));
        Assert.Equal(WifiAuthKind.Unsupported, WifiAuthenticationPolicy.Classify(missingCipherAuth));
        Assert.Equal(WifiAuthKind.Unsupported, WifiAuthenticationPolicy.Classify(oneXAuth));
        Assert.Equal(WifiAuthKind.Unsupported, WifiAuthenticationPolicy.Classify(wepZhAuth));
        Assert.Equal(WifiAuthKind.Open, WifiAuthenticationPolicy.Classify(trueOpenAuth));

        // 模拟原生清点失败回退 netsh 返回 Open+WEP：开放直连必须拒绝复用。
        var fallbackWepWifi = new FakeDirectWifiClient
        {
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Legacy-WEP", "Legacy-WEP", wepEnAuth)])
        };
        var attempt = await CreateTransaction(fallbackWepWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Legacy-WEP", "Open", false, null, false, false, null, false),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.False(attempt.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.ExistingSecurityMismatch, attempt.FailureKind);
        Assert.Empty(fallbackWepWifi.ConnectedProfiles);
    }

    [Fact]
    public async Task 预登记备用网络验证成功后保存自动连接并按原配置名切回原网络()
    {
        var wifi = new FakeDirectWifiClient
        {
            CurrentSsid = "Office-5G",
            InventoryResult = new SavedWifiProfileInventory(true,
                [new SavedWifiProfile("Office-Profile-Custom", "Office-5G", "WPA2-Personal", true)])
        };
        wifi.ExistingWindowsProfiles["Office-Profile-Custom"] = ("Office-5G", "WPA2-Personal", true);
        var settings = new AppSettings { ExcludedWifiSsids = ["Backup-5G"] };
        AppSettings? savedSnapshot = null;
        var confirmPairs = new List<(string? Current, string Target)>();

        var result = await CreateTransaction(wifi).ExecuteAsync(
            new WifiDirectConnectRequest(
                Ssid: "Backup-5G",
                Authentication: "WPA2-PSK",
                IsSecure: true,
                Password: "backup-password",
                AddToRecoveryList: true,
                ExistingInRecoveryList: false,
                ExistingProfileName: null,
                ExistingParticipatesInRecovery: false,
                ReturnToPreviousNetwork: true,
                ConfirmBeforeTouch: true),
            settings, [], s => savedSnapshot = s,
            (cur, target) => { confirmPairs.Add((cur, target)); return Task.FromResult(true); },
            CancellationToken.None);

        Assert.True(result.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.None, result.FailureKind);
        Assert.True(result.RestoredPreviousNetwork);
        Assert.True(result.CommittedWindowsAutoConnect);
        Assert.Equal([("Office-5G", "Backup-5G")], confirmPairs);
        // 仅连接临时配置验证一次，不冗余二次连接正式配置后再切回；切回时使用原网络的真实 Windows 配置名。
        Assert.Equal(2, wifi.ConnectedProfiles.Count);
        Assert.StartsWith("NetGuardian-Verify-", wifi.ConnectedProfiles[0]);
        Assert.Equal("Office-Profile-Custom", wifi.ConnectedProfiles[1]);
        Assert.Equal("Office-5G", wifi.CurrentSsid);
        var finalCall = Assert.Single(wifi.SavedFinalCalls);
        Assert.True(finalCall.Automatic);
        Assert.Single(wifi.ExactDeletedHandles);
        Assert.NotNull(savedSnapshot);
        Assert.DoesNotContain("Backup-5G", savedSnapshot!.ExcludedWifiSsids);
        var persisted = Assert.Single(savedSnapshot.Profiles, p => p.Ssid == "Backup-5G");
        Assert.True(persisted.ParticipatesInRecovery);
        Assert.True(persisted.WindowsAutoConnect);
    }

    [Fact]
    public async Task 预登记已手动保存的开放热点加入恢复列表时升级自动模式并支持写盘失败回滚备份()
    {
        var adapterGuid = Guid.NewGuid();
        var wifi = new FakeDirectWifiClient
        {
            InterfaceGuid = adapterGuid,
            CurrentSsid = "Office-5G",
            InventoryResult = new SavedWifiProfileInventory(true, [
                new SavedWifiProfile("Office-5G", "Office-5G", "WPA2-Personal", true, adapterGuid),
                new SavedWifiProfile("CampusFree", "CampusFree", "Open", false, adapterGuid)
            ])
        };
        wifi.ExistingWindowsProfiles["Office-5G"] = ("Office-5G", "WPA2-Personal", true);
        wifi.ExistingWindowsProfiles["CampusFree"] = ("CampusFree", "Open", false);
        var settings = new AppSettings { ExcludedWifiSsids = ["CampusFree"] };
        AppSettings? saved = null;

        var res = await CreateTransaction(wifi).ExecuteAsync(
            new WifiDirectConnectRequest(
                Ssid: "CampusFree",
                Authentication: "Open",
                IsSecure: false,
                Password: null,
                AddToRecoveryList: true,
                ExistingInRecoveryList: false,
                ExistingProfileName: null,
                ExistingParticipatesInRecovery: false,
                ReturnToPreviousNetwork: true,
                ConfirmBeforeTouch: true),
            settings, [], s => saved = s, (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(res.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.None, res.FailureKind);
        Assert.True(res.TouchedWindowsProfile);
        Assert.True(res.CommittedWindowsAutoConnect);
        Assert.True(res.RestoredPreviousNetwork);
        Assert.Equal("Office-5G", wifi.CurrentSsid);
        var modeUpdate = Assert.Single(wifi.SavedFinalCalls);
        Assert.True(modeUpdate.Automatic);
        Assert.True(modeUpdate.AllowOverwrite);
        Assert.DoesNotContain("CampusFree", saved!.ExcludedWifiSsids);
        var profile = Assert.Single(saved.Profiles, p => p.Ssid == "CampusFree");
        Assert.False(profile.HasModeConflict);
        Assert.True(profile.ParticipatesInRecovery);

        // 写盘失败时按备份还原既有开放配置为原 manual 模式，同时仍回切原网络。
        var failWifi = new FakeDirectWifiClient
        {
            InterfaceGuid = adapterGuid,
            CurrentSsid = "Office-5G",
            InventoryResult = wifi.InventoryResult
        };
        failWifi.ExistingWindowsProfiles["Office-5G"] = ("Office-5G", "WPA2-Personal", true);
        failWifi.ExistingWindowsProfiles["CampusFree"] = ("CampusFree", "Open", false);

        var failRes = await CreateTransaction(failWifi).ExecuteAsync(
            new WifiDirectConnectRequest("CampusFree", "Open", false, null, true, false, null, false,
                ReturnToPreviousNetwork: true, ConfirmBeforeTouch: true),
            new AppSettings { ExcludedWifiSsids = ["CampusFree"] }, [],
            _ => throw new IOException("模拟写盘失败"),
            (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(failRes.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.LocalSettingsSaveFailed, failRes.FailureKind);
        Assert.False(failRes.CommittedWindowsAutoConnect);
        Assert.True(failRes.RestoredPreviousNetwork);
        Assert.Single(failWifi.RestoredBackups);
        Assert.Equal("Office-5G", failWifi.CurrentSsid);
    }

    [Fact]
    public async Task 编辑已有恢复条目支持重命名SSID保留策略且处理取消回切失败与空白认证()
    {
        // 1. 重命名既有禁用条目：保留 ParticipatesInRecovery=false（写成 manual），原位更新 SSID 与 Priority。
        var renameWifi = new FakeDirectWifiClient
        {
            CurrentSsid = "Office-5G",
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Office-5G", "Office-5G", "WPA2-Personal", true)])
        };
        renameWifi.ExistingWindowsProfiles["Office-5G"] = ("Office-5G", "WPA2-Personal", true);
        var existingDisabled = new WifiProfile
        {
            Ssid = "OldBackup",
            PortalAuth = new PortalAuthConfig { Enabled = true, Ready = true },
            Priority = 1,
            Enabled = false,
            AutoConnect = false,
            CredentialSaved = false,
            Security = "WPA2-Personal"
        };
        AppSettings? renamedSnapshot = null;

        var renameRes = await CreateTransaction(renameWifi).ExecuteAsync(
            new WifiDirectConnectRequest(
                Ssid: "NewBackup",
                Authentication: "WPA3-SAE",
                IsSecure: true,
                Password: "new-password",
                AddToRecoveryList: false,
                ExistingInRecoveryList: true,
                ExistingProfileName: null,
                ExistingParticipatesInRecovery: false,
                ReturnToPreviousNetwork: true,
                ConfirmBeforeTouch: true,
                ReplaceProfileSsid: "OldBackup"),
            new AppSettings(), [existingDisabled], s => renamedSnapshot = s, (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.True(renameRes.Connected);
        Assert.True(renameRes.RestoredPreviousNetwork);
        Assert.False(renameRes.CommittedWindowsAutoConnect);
        var updated = Assert.Single(renamedSnapshot!.Profiles);
        Assert.Equal("NewBackup", updated.Ssid);
        Assert.Contains("OldBackup", renamedSnapshot.ExcludedWifiSsids);
        Assert.False(updated.PortalAuth!.Ready);
        Assert.True(existingDisabled.PortalAuth!.Ready);
        Assert.Equal(1, updated.Priority);
        Assert.False(updated.ParticipatesInRecovery);
        Assert.True(updated.CredentialSaved);
        Assert.Equal("WPA3-SAE", updated.Security);

        // 2. ConfirmBeforeTouch 拒绝确认：不触发任何系统写入或切换。
        var declineWifi = new FakeDirectWifiClient { CurrentSsid = "Office-5G" };
        var declineRes = await CreateTransaction(declineWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Backup-5G", "WPA2-PSK", true, "secret", true, false, null, false,
                ReturnToPreviousNetwork: true, ConfirmBeforeTouch: true),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(false), CancellationToken.None);
        Assert.Equal(WifiDirectConnectFailureKind.CancelledByUser, declineRes.FailureKind);
        Assert.Empty(declineWifi.SavedTempCalls);
        Assert.Empty(declineWifi.ConnectedProfiles);

        // 3. 验证通过并保存后，回切原网络失败：仍保留已保存快照，显式标记 RestoredPreviousNetwork=false 并输出警告。
        var restoreFailWifi = new FakeDirectWifiClient
        {
            CurrentSsid = "Office-5G",
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Office-5G", "Office-5G", "WPA2-Personal", true)]),
            FailConnectAttemptNumber = 2
        };
        restoreFailWifi.ExistingWindowsProfiles["Office-5G"] = ("Office-5G", "WPA2-Personal", true);
        var restoreWarnings = new List<string>();
        AppSettings? savedDespiteRestoreFail = null;

        var restoreFailRes = await CreateTransaction(restoreFailWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Backup-5G", "WPA2-PSK", true, "good-pass", true, false, null, false,
                ReturnToPreviousNetwork: true, ConfirmBeforeTouch: true),
            new AppSettings(), [], s => savedDespiteRestoreFail = s, (_, _) => Task.FromResult(true), CancellationToken.None,
            onWarning: restoreWarnings.Add);

        Assert.True(restoreFailRes.Connected);
        Assert.Equal(WifiDirectConnectFailureKind.None, restoreFailRes.FailureKind);
        Assert.False(restoreFailRes.RestoredPreviousNetwork);
        Assert.NotNull(savedDespiteRestoreFail);
        Assert.Contains(restoreWarnings, w => w.Contains("Office-5G"));

        // 4. 临时验证失败时（当前已连其他网络且在连接期间断离原网）：finally 清理临时配置并尽力恢复原网络。
        var abortWifi = new FakeDirectWifiClient
        {
            CurrentSsid = "Office-5G",
            InventoryResult = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Office-5G", "Office-5G", "WPA2-Personal", true)]),
            RejectTempConnect = true
        };
        abortWifi.ExistingWindowsProfiles["Office-5G"] = ("Office-5G", "WPA2-Personal", true);
        abortWifi.OnConnectProfile = (profileName, _) =>
        {
            if (profileName.StartsWith("NetGuardian-Verify-", StringComparison.Ordinal)) abortWifi.CurrentSsid = null;
        };

        var abortRes = await CreateTransaction(abortWifi).ExecuteAsync(
            new WifiDirectConnectRequest("Backup-5G", "WPA2-PSK", true, "wrong-pass", true, false, null, false,
                ReturnToPreviousNetwork: true, ConfirmBeforeTouch: true),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(abortRes.Connected);
        Assert.Empty(abortWifi.SavedFinalCalls);
        Assert.Single(abortWifi.ExactDeletedHandles);
        Assert.Equal("Office-5G", abortWifi.CurrentSsid);

        // 5. 手动添加未填认证类型时拒绝静默猜测，返回明确提示。
        var blankAuthWifi = new FakeDirectWifiClient();
        var blankAuthRes = await CreateTransaction(blankAuthWifi).ExecuteAsync(
            new WifiDirectConnectRequest("ManualNet", "", true, "secret", true, false, null, false,
                ReturnToPreviousNetwork: true, ConfirmBeforeTouch: true),
            new AppSettings(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.Equal(WifiDirectConnectFailureKind.UnsupportedSecurity, blankAuthRes.FailureKind);
        Assert.Contains("WPA2-Personal", blankAuthRes.Error);
    }

    [Fact]
    public async Task 进度展示异常不应中断清理和回切()
    {
        var wifi = new FakeDirectWifiClient { CurrentSsid = "Office", RejectTempConnect = true };
        wifi.OnConnectProfile = (name, _) =>
        {
            if (name.StartsWith("NetGuardian-Verify-", StringComparison.Ordinal)) wifi.CurrentSsid = null;
        };
        var result = await CreateTransaction(wifi).ExecuteAsync(
            WifiDirectConnectRequest.ForValidation("Backup", "WPA2-PSK", true, "backup-pass", null),
            new(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true),
            CancellationToken.None, onStage: stage =>
            {
                if (stage == WifiTransactionStage.Cleaning) throw new InvalidOperationException("模拟进度控件不可用");
            });
        Assert.Equal(WifiDirectConnectFailureKind.ConnectionFailed, result.FailureKind);
        Assert.Single(wifi.ExactDeletedHandles);
        Assert.Equal("Office", wifi.CurrentSsid);
        Assert.True(result.RestoredPreviousNetwork);
        Assert.Contains(result.CleanupWarnings!, w => w.Contains("进度"));
    }

    [Fact]
    public async Task 主动取消验证仍清理临时配置回切复测且不提交()
    {
        using var cancel = new CancellationTokenSource();
        var wifi = new FakeDirectWifiClient { CurrentSsid = "Office" };
        var stages = new List<WifiTransactionStage>();
        var tester = new FakeDirectConnectivityTester
        {
            OnCheck = ssid =>
            {
                if (ssid == "Backup") cancel.Cancel();
                return new ConnectivityReport { CurrentSsid = ssid, State = NetworkState.Healthy };
            }
        };
        var result = await new WifiDirectConnectTransaction(wifi, tester).ExecuteAsync(
            WifiDirectConnectRequest.ForValidation("Backup", "WPA2-PSK", true, "backup-pass", null),
            new(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true),
            CancellationToken.None, onStage: stages.Add, cancelVerification: cancel.Token);
        Assert.Equal(WifiDirectConnectFailureKind.CancelledByUser, result.FailureKind);
        Assert.True(result.TouchedWindowsProfile);
        Assert.True(result.RestoredPreviousNetwork);
        Assert.Equal("Office", result.Report!.CurrentSsid);
        Assert.Null(result.SavedSettingsSnapshot);
        Assert.Single(wifi.ExactDeletedHandles);
        Assert.Empty(wifi.SavedFinalCalls);
        Assert.Equal([WifiTransactionStage.Verifying, WifiTransactionStage.Cleaning,
            WifiTransactionStage.Restoring, WifiTransactionStage.Rechecking], stages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 目标与原网的公网检查独立保存且开始提交后不再接受用户取消(bool targetOk)
    {
        var wifi = new FakeDirectWifiClient { CurrentSsid = "Office" };
        using var cancel = new CancellationTokenSource();
        var tester = new FakeDirectConnectivityTester
        {
            OnCheck = ssid => new ConnectivityReport { CurrentSsid = ssid,
                State = (ssid == "Backup") == targetOk ? NetworkState.Healthy : NetworkState.InternetIssue }
        };
        var result = await new WifiDirectConnectTransaction(wifi, tester).ExecuteAsync(
            WifiDirectConnectRequest.ForValidation("Backup", "WPA2-PSK", true, "backup-pass", null),
            new(), [], _ => { }, (_, _) => Task.FromResult(true), CancellationToken.None,
            onStage: stage => { if (stage == WifiTransactionStage.Saving) cancel.Cancel(); },
            cancelVerification: cancel.Token);
        Assert.Equal("Office", result.PreviousSsid);
        Assert.Equal("Backup", result.TargetReport!.CurrentSsid);
        Assert.Equal(targetOk, result.TargetReport.Ok);
        Assert.Equal(!targetOk, result.Report!.Ok);
        Assert.True(Assert.Single(result.SavedSettingsSnapshot!.Profiles).ParticipatesInRecovery);
    }

    [Fact]
    public async Task 回切后只返回重新检测的原网络报告且复测期间换网不误报()
    {
        foreach (var switched in new[] { false, true })
        {
            var wifi = new FakeDirectWifiClient { CurrentSsid = "Office" };
            var checks = new List<string?>();
            var tester = new FakeDirectConnectivityTester
            {
                OnCheck = ssid =>
                {
                    checks.Add(ssid);
                    if (switched && ssid == "Office") wifi.CurrentSsid = "Other";
                    return new ConnectivityReport { State = NetworkState.Healthy, CurrentSsid = ssid };
                }
            };
            var result = await new WifiDirectConnectTransaction(wifi, tester).ExecuteAsync(
                WifiDirectConnectRequest.ForValidation("Backup", "WPA2-PSK", true, "backup-pass", null),
                new(), [], _ => { }, (_, _) => Task.FromResult(true), CancellationToken.None);
            Assert.Equal(["Backup", "Office"], checks);
            Assert.Equal(!switched, result.RestoredPreviousNetwork);
            if (switched) Assert.Null(result.Report);
            else Assert.Equal("Office", result.Report!.CurrentSsid);
        }
    }

    [Fact]
    public async Task 手动重复添加或确认前导入不得重新启用已有停用条目()
    {
        var wifi = new FakeDirectWifiClient();
        var existing = new WifiProfile { Ssid = "Backup", Enabled = false, AutoConnect = true };
        var result = await CreateTransaction(wifi).ExecuteAsync(
            WifiDirectConnectRequest.ForValidation("Backup", "WPA2-PSK", true, "backup-pass", existing),
            new(), [existing], _ => { }, (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(Assert.Single(wifi.SavedFinalCalls).Automatic);
        var saved = Assert.Single(result.SavedSettingsSnapshot!.Profiles);
        Assert.False(saved.Enabled);
        Assert.True(saved.AutoConnect);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 确认或临时清理期间取消不得提交配置(bool duringConfirmation)
    {
        using var cts = new CancellationTokenSource();
        var wifi = new FakeDirectWifiClient { CurrentSsid = "Office" };
        if (!duringConfirmation) wifi.OnDelete = cts.Cancel;
        var saved = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateTransaction(wifi).ExecuteAsync(
            new("Backup", "WPA2-PSK", true, "backup-pass", true, false, null, false, true, true),
            new(), [], _ => saved = true, (_, _) =>
            {
                if (duringConfirmation) cts.Cancel();
                return Task.FromResult(true);
            }, cts.Token));
        Assert.False(saved);
        Assert.Empty(wifi.ExistingWindowsProfiles);
        Assert.Equal("Office", wifi.CurrentSsid);
        if (duringConfirmation) Assert.Empty(wifi.SavedTempCalls);
        else Assert.Equal(2, wifi.ExactDeletedHandles.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 保存失败后回切以实际关联为准并丢弃临时报告(bool associated)
    {
        var wifi = new FakeDirectWifiClient { CurrentSsid = "Office", IgnoreOfficeAssociation = !associated };
        wifi.OnConnectProfile = (_, _) => wifi.ExistingWindowsProfiles["Backup"] = ("Backup", "Open", false);
        var result = await CreateTransaction(wifi).ExecuteAsync(
            new("Backup", "WPA2-PSK", true, "backup-pass", true, false, null, false, true, true),
            new(), [], _ => throw new InvalidOperationException(), (_, _) => Task.FromResult(true), CancellationToken.None);
        Assert.Equal(WifiDirectConnectFailureKind.SaveProfileFailed, result.FailureKind);
        Assert.Equal(associated, result.RestoredPreviousNetwork);
        Assert.Null(result.Report);
        if (!associated) Assert.Contains(result.CleanupWarnings!, w => w.Contains("超时") && !w.Contains("已保存"));
    }

    [Fact]
    public void 开放网络修改模式保留隐藏标记并拒绝认证归属或策略变化()
    {
        var xml = NetshWifiClient.BuildWlanProfileXml("Cafe", "Cafe", null, "Open", false)
            .Replace("</SSIDConfig>", "<nonBroadcast>true</nonBroadcast></SSIDConfig>");
        var updated = NativeWifiScanner.UpdateOpenConnectionMode("Cafe", "Cafe", xml, 2, true);
        Assert.Contains("<nonBroadcast>true</nonBroadcast>", updated);
        Assert.True(NativeWifiScanner.ParseProfileXml("Cafe", updated)!.AutoConnect);
        var changed = NetshWifiClient.BuildWlanProfileXml("Cafe", "Cafe", "test-password", "WPA2-PSK", false);
        foreach (var (ssid, original, flags) in new[] { ("Cafe", changed, 0u), ("Other", xml, 0u), ("Cafe", xml, 1u) })
            Assert.Throws<InvalidOperationException>(() => NativeWifiScanner.UpdateOpenConnectionMode("Cafe", ssid, original, flags, true));
    }

    private static WifiDirectConnectTransaction CreateTransaction(FakeDirectWifiClient wifi)
        => new(
            wifi,
            new FakeDirectConnectivityTester(),
            connectionTimeout: TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromMilliseconds(10),
            disconnectPollDelay: TimeSpan.FromMilliseconds(10),
            restoreTimeout: TimeSpan.FromMilliseconds(200));

    private sealed class FakeDirectConnectivityTester : IConnectivityTester
    {
        public Func<string?, ConnectivityReport>? OnCheck { get; init; }
        public ConnectivityReport NextReport { get; set; } = new() { State = NetworkState.Healthy };
        public Task<ConnectivityReport> RunFullCheckAsync(MonitorPolicy policy, string? currentSsid, WifiAdapterDiagnostics? diagnostics, CancellationToken cancellationToken = default)
            => Task.FromResult(OnCheck?.Invoke(currentSsid) ?? NextReport);
        public Task<ConnectivityReport> CheckAsync(MonitorPolicy policy, string? currentSsid, CancellationToken cancellationToken = default)
            => Task.FromResult(NextReport);
        public Task<ConnectivityReport> RunQuickCheckAsync(MonitorPolicy policy, string? currentSsid, WifiAdapterDiagnostics? diagnostics, CancellationToken cancellationToken = default)
            => Task.FromResult(NextReport);
    }

    private sealed class FakeDirectWifiClient : IWifiClient
    {
        public Guid InterfaceGuid { get; set; } = Guid.NewGuid();
        public string? CurrentSsid { get; set; }
        public SavedWifiProfileInventory InventoryResult { get; set; } = new(true, []);
        public Dictionary<string, (string Ssid, string Auth, bool Auto)> ExistingWindowsProfiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string ProfileName, string Ssid, string Auth)> SavedTempCalls { get; } = [];
        public List<(string ProfileName, string Ssid, string Auth, bool Automatic, bool AllowOverwrite)> SavedFinalCalls { get; } = [];
        public List<WifiSavedProfileHandle> ExactDeletedHandles { get; } = [];
        public List<WifiProfileBackup> RestoredBackups { get; } = [];
        public List<string> ConnectedProfiles { get; } = [];
        public int DisconnectCalls { get; private set; }
        public bool KeepConnectedAfterDisconnect { get; set; }
        public bool ConnectionReadFails { get; set; }
        public bool FailConnectionReadAfterDisconnect { get; set; }
        public bool RejectConnect { get; set; }
        public bool RejectTempConnect { get; set; }
        public int? FailConnectAttemptNumber { get; set; }
        public bool DeleteExactShouldFail { get; set; }
        public Action? OnDelete { get; set; }
        public bool IgnoreOfficeAssociation { get; set; }
        public Action<string, string>? OnConnectProfile { get; set; }
        private int _connectAttempts;
        public string? LastConnectionFailure { get; private set; }

        public Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WifiNetwork>>([]);
        public Task<string?> GetCurrentSsidAsync(CancellationToken cancellationToken = default) => Task.FromResult(CurrentSsid);
        public Task<WifiConnectionInfo> GetConnectionInfoAsync(CancellationToken cancellationToken = default)
        {
            if (ConnectionReadFails || (FailConnectionReadAfterDisconnect && DisconnectCalls > 0))
            {
                return Task.FromResult(new WifiConnectionInfo(false, false, Error: "模拟查询接口失败"));
            }
            return Task.FromResult(new WifiConnectionInfo(true, !string.IsNullOrWhiteSpace(CurrentSsid), CurrentSsid));
        }
        public Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new WifiAdapterDiagnostics("WLAN", true, true, true, true, "已连接", "正常", AdapterEnabled: true));
        public Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(ExistingWindowsProfiles.Keys.ToList());
        public Task<SavedWifiProfileInventory> GetSavedProfilesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(InventoryResult);
        public Task<bool> TryEnableWifiAdapterAsync(string? adapterName, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<string?> GetSavedPasswordAsync(string ssid, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<WifiSavedProfileHandle?> SaveTemporaryProfileAsync(string profileName, string ssid, string? password, string authentication, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default)
        {
            _ = NetshWifiClient.BuildWlanProfileXml(profileName, ssid, password, authentication, automatic: false);
            SavedTempCalls.Add((profileName, ssid, authentication));
            ExistingWindowsProfiles[profileName] = (ssid, authentication, false);
            return Task.FromResult<WifiSavedProfileHandle?>(new WifiSavedProfileHandle(preferredInterfaceGuid ?? InterfaceGuid, profileName, ssid, CreatedNew: true));
        }

        public Task<WifiSavedProfileHandle?> SaveFinalProfileAsync(string profileName, string ssid, string? password, string authentication, bool automatic, bool allowOverwrite, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default)
        {
            _ = NetshWifiClient.BuildWlanProfileXml(profileName, ssid, password, authentication, automatic);
            var existed = ExistingWindowsProfiles.TryGetValue(profileName, out var previous);
            if (existed && !allowOverwrite) return Task.FromResult<WifiSavedProfileHandle?>(null);
            var backup = existed
                ? new WifiProfileBackup(preferredInterfaceGuid ?? InterfaceGuid, profileName, previous.Ssid, $"<backup>{previous.Ssid}</backup>", 0, previous.Auto)
                : null;
            SavedFinalCalls.Add((profileName, ssid, authentication, automatic, allowOverwrite));
            ExistingWindowsProfiles[profileName] = (ssid, authentication, automatic);
            return Task.FromResult<WifiSavedProfileHandle?>(new WifiSavedProfileHandle(preferredInterfaceGuid ?? InterfaceGuid, profileName, ssid, CreatedNew: !existed, Backup: backup));
        }

        public Task<bool> ConnectAsync(string ssid, CancellationToken cancellationToken = default)
            => ConnectProfileAsync(ssid, ssid, cancellationToken);

        public Task<bool> ConnectProfileAsync(string profileName, string ssid, CancellationToken cancellationToken = default)
        {
            _connectAttempts++;
            ConnectedProfiles.Add(profileName);
            OnConnectProfile?.Invoke(profileName, ssid);
            if (RejectConnect || (RejectTempConnect && profileName.StartsWith("NetGuardian-Verify-", StringComparison.Ordinal))
                || (FailConnectAttemptNumber is { } failAt && _connectAttempts == failAt))
            {
                LastConnectionFailure = "密码错误或连接被拒绝";
                return Task.FromResult(false);
            }
            if (!IgnoreOfficeAssociation || ssid != "Office") CurrentSsid = ssid;
            return Task.FromResult(true);
        }

        public Task<WifiProfileDeleteResult> DeleteExactProfileAsync(WifiSavedProfileHandle handle, CancellationToken cancellationToken = default)
        {
            ExactDeletedHandles.Add(handle);
            OnDelete?.Invoke();
            if (DeleteExactShouldFail) return Task.FromResult(new WifiProfileDeleteResult(false, "模拟删除失败"));
            ExistingWindowsProfiles.Remove(handle.ProfileName);
            return Task.FromResult(new WifiProfileDeleteResult(true));
        }

        public Task<WifiProfileDeleteResult> RestoreProfileBackupAsync(WifiProfileBackup backup, CancellationToken cancellationToken = default)
        {
            RestoredBackups.Add(backup);
            ExistingWindowsProfiles[backup.ProfileName] = (backup.Ssid, "Restored", backup.OriginalAutoConnect);
            return Task.FromResult(new WifiProfileDeleteResult(true));
        }

        public Task<bool> DisconnectAsync(CancellationToken cancellationToken = default)
        {
            DisconnectCalls++;
            if (!KeepConnectedAfterDisconnect) CurrentSsid = null;
            return Task.FromResult(true);
        }
    }
}
