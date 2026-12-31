using System.Text.Json.Nodes;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DesktopHandoffTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ng-handoff-");
    private string User => Path.Combine(_root.FullName, "user.json");
    private string Machine => Path.Combine(_root.FullName, "machine.json");
    private SettingsStore OpenDesktop() => new(User, Machine);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 复制配置后原窗口不得继续向用户文件保存暂停或策略(bool pause)
    {
        var desktop = OpenDesktop();
        desktop.Save(new AppSettings());
        var form = desktop.Load();
        var before = File.ReadAllText(User);
        File.Copy(User, Machine);
        if (pause) form.Policy.PauseRecoveryUntilUtc = DateTimeOffset.UtcNow.AddHours(1);
        else form.Policy.CheckIntervalSeconds = 123;
        Assert.ThrowsAny<IOException>(() => desktop.Save(form));
        Assert.Equal(before, File.ReadAllText(User));
        Assert.Equal(before, File.ReadAllText(Machine));
    }

    [Fact]
    public void 完全退出重开后写共享文件且保留用户文件()
    {
        var old = OpenDesktop();
        old.Save(new AppSettings());
        File.Copy(User, Machine);
        var reopened = OpenDesktop();
        var form = reopened.Load();
        form.Policy.PauseRecoveryUntilUtc = DateTimeOffset.UtcNow.AddHours(1);
        reopened.Save(form);
        Assert.Equal(form.Policy.PauseRecoveryUntilUtc, new SettingsStore(Machine).Load().Policy.PauseRecoveryUntilUtc);
        Assert.Null(new SettingsStore(User).Load().Policy.PauseRecoveryUntilUtc);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void 注册期间拒绝并发写并根据实际落盘和脚本结果决定是否恢复(bool successOrTimeout, bool copied, bool locked)
    {
        var desktop = OpenDesktop();
        desktop.Save(new AppSettings());
        var form = desktop.Load();
        desktop.BeginRegistration();
        Assert.Equal(DesktopSettingsState.Registering, desktop.DesktopState);
        Assert.Throws<SettingsConflictException>(() => desktop.Save(form));
        Assert.Throws<SettingsConflictException>(() => desktop.InitializePrimaryIfNew(form));
        Assert.False(desktop.TryUpdatePrimary(_ => true, out _));
        if (copied) File.Copy(User, Machine);
        Assert.False(desktop.TryChangeSharedPause(null, DateTimeOffset.UtcNow.AddHours(1)));
        desktop.EndRegistration(successOrTimeout);
        Assert.Equal(locked ? DesktopSettingsState.ReopenRequired : DesktopSettingsState.Local, desktop.DesktopState);
        if (locked) Assert.Throws<SettingsConflictException>(() => desktop.Save(form));
        else desktop.Save(form);
        Assert.Equal(copied, desktop.TryReadSharedPause(out _));
        Assert.Equal(copied, File.Exists(Machine));
    }

    [Fact]
    public void 旧窗口只改共享暂停且并发变更不能被旧按钮撤销()
    {
        var desktop = OpenDesktop();
        desktop.Save(new AppSettings());
        var userBefore = File.ReadAllText(User);
        desktop.BeginRegistration();
        File.Copy(User, Machine);
        desktop.EndRegistration(true);
        var backend = new SettingsStore(Machine);
        Assert.True(backend.TryUpdatePrimary(s => { s.Policy.CheckIntervalSeconds = 83; return true; }, out _));
        Assert.True(desktop.TryReadSharedPause(out var expected));
        var until = DateTimeOffset.UtcNow.AddHours(1);
        Assert.True(desktop.TryChangeSharedPause(expected, until));
        Assert.True(backend.TryLoadPrimary(out var read));
        Assert.Equal(until, read.Policy.PauseRecoveryUntilUtc);
        Assert.Equal(83, read.Policy.CheckIntervalSeconds);
        Assert.False(desktop.TryChangeSharedPause(expected, null));
        Assert.True(desktop.TryChangeSharedPause(until, null));
        Assert.Null(backend.Load().Policy.PauseRecoveryUntilUtc);
        Assert.Equal(userBefore, File.ReadAllText(User));
        Assert.Equal(DesktopSettingsState.ReopenRequired, desktop.DesktopState);
        Assert.Equal(DesktopSettingsState.Shared, OpenDesktop().DesktopState);
    }

    [Fact]
    public void 共享配置损坏或消失不使用备份且不再写回原目录()
    {
        var desktop = OpenDesktop();
        desktop.Save(new AppSettings());
        File.Copy(User, Machine + ".bak");
        File.WriteAllText(Machine, "{");
        Assert.False(desktop.TryReadSharedPause(out _));
        Assert.False(desktop.TryChangeSharedPause(null, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal("{", File.ReadAllText(Machine));
        File.Delete(Machine);
        Assert.False(desktop.TryChangeSharedPause(null, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Throws<SettingsConflictException>(() => desktop.Save(new AppSettings()));
        Assert.False(File.Exists(Machine));
    }

    [Fact]
    public void 已在共享目录的窗口注册失败仍可保存且显式配置独立()
    {
        new SettingsStore(Machine).Save(new AppSettings());
        var desktop = OpenDesktop();
        desktop.BeginRegistration();
        desktop.EndRegistration(false);
        Assert.Equal(DesktopSettingsState.Shared, desktop.DesktopState);
        desktop.Save(desktop.Load());
        new SettingsStore(User).Save(new AppSettings());
        Assert.True(File.Exists(User));
    }

    [Fact]
    public void 共享暂停保留未识别字段且拿不到写锁时不误报()
    {
        var desktop = OpenDesktop();
        desktop.Save(new AppSettings());
        var doc = JsonNode.Parse(File.ReadAllText(User))!;
        doc["futureVersion"] = 7;
        doc["policy"]!["extra"] = "keep";
        File.WriteAllText(Machine, doc.ToJsonString());
        var requested = DateTimeOffset.UtcNow.AddHours(1);
        using (NetGuardian.Core.Runtime.AtomicStateFile.Acquire(Machine))
            Assert.False(desktop.TryChangeSharedPause(null, requested));
        Assert.True(desktop.TryReadSharedPause(out var before));
        Assert.Null(before);
        Assert.True(desktop.TryChangeSharedPause(null, requested));
        doc["policy"]!["pauseRecoveryUntilUtc"] = requested;
        // 两侧都按持久化 JSON 比较，避免把内存 DateTimeOffset 和盘上的 JSON 字符串视为不同类型。
        var expected = JsonNode.Parse(doc.ToJsonString())!;
        var actual = JsonNode.Parse(File.ReadAllText(Machine))!;
        Assert.Equal(expected.ToJsonString(), actual.ToJsonString());
        Assert.True(desktop.TryReadSharedPause(out var readBack));
        Assert.Equal(requested, readBack);
    }

    public void Dispose() => _root.Delete(true);
}
