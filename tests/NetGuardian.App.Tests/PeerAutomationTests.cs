using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class PeerAutomationTests
{
    [Fact]
    public async Task 慢写不阻塞标记且失败的批次按原顺序重试后核对()
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("ng-mark-queue-");
        using var started = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var results = new List<(Clip Clip, int Generation, bool Confirmed)>();
        var store = new ClipStore(folder.FullName);
        var blocked = true;
        var queue = new PeerClipWriter((clip, generation, confirmed) => results.Add((clip, generation, confirmed)),
            (history, clip) =>
            {
                started.Set();
                if (!resume.Wait(6000) || blocked) throw new System.IO.IOException();
                return history.SaveFile(clip);
            });
        try
        {
            var time = DateTimeOffset.UtcNow;
            var a = new Clip(time, Marker.Stutter, [new(new(time))]);
            var b = new Clip(time.AddSeconds(10), Marker.PeerStutter, [new(new(time.AddSeconds(10)))]);
            var first = queue.Write(store, [a], 1);
            Assert.True(started.Wait(3000));
            Assert.Same(first, queue.Write(store, [b], 2));
            Assert.Equal(2, queue.Count);
            Assert.Empty(results);
            resume.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(queue.Failed);
            Assert.Equal(2, queue.Count);
            Assert.Empty(results);
            blocked = false;
            await queue.Write(store, [], 2).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(queue.Failed);
            Assert.Equal(0, queue.Count);
            Assert.Equal([(a, 1, true), (b, 2, true)], results.ToArray());
            Assert.Equal(2, store.History().Length);
        }
        finally { resume.Set(); folder.Delete(true); }
    }

    [Fact]
    public void 快捷键注册冲突不抢占热键且重复按键限频并在关闭后注销()
    {
        int released = 0, calls = 0;
        var key = new PeerHotkey((_, _, _, _) => false, (_, _) => { released++; return true; });
        Assert.False(key.Enable(1, 0x77, () => { calls++; return true; }));
        Assert.False(key.Accept(0x312, PeerHotkey.Id, 10));
        key.Dispose();
        Assert.Equal(0, released);
        using (var hotkey = new PeerHotkey((_, _, modifiers, _) => modifiers == 0x4003,
            (_, _) => { released++; return true; }))
        {
            Assert.False(hotkey.Enable(1, 65, () => { calls++; return true; }));
            Assert.True(hotkey.Enable(1, 0x77, () => { calls++; return true; }));
            Assert.False(hotkey.Accept(0x312, 3, 10));
            Assert.True(hotkey.Accept(0x312, PeerHotkey.Id, 10));
            Assert.False(hotkey.Accept(0x312, PeerHotkey.Id, 100));
            Assert.True(hotkey.Accept(0x312, PeerHotkey.Id, 12000));
        }
        Assert.Equal(2, calls);
        Assert.Equal(1, released);
    }

    [Fact]
    public void 手动停止后同实例不再触发不同实例可重开且不能接管其他来源()
    {
        var rule = new PeerAppTrigger();
        var a = new AppInstance(18, 900);
        var b = new AppInstance(18, 2000);
        Assert.Equal(TriggerDecision.None, rule.Check([a], 0, SamplingOwner.None));
        rule.Enable(60);
        Assert.Equal(TriggerDecision.None, rule.Check([], 0, SamplingOwner.None));
        Assert.Equal(TriggerDecision.Start, rule.Check([a], 10, SamplingOwner.None));
        rule.ManualStop([a]);
        Assert.Equal(TriggerDecision.None, rule.Check([a], 20, SamplingOwner.None));
        Assert.Equal(TriggerDecision.Start, rule.Check([a, b], 30, SamplingOwner.None));
        Assert.Equal(TriggerDecision.None, rule.Check([a, b], 40, SamplingOwner.Application));
        Assert.Equal(TriggerDecision.Stop, rule.Check([a, b], 60_030, SamplingOwner.Application));
        Assert.Equal(TriggerDecision.None, rule.Check([a, b], 60_040, SamplingOwner.None));
        foreach (var owner in new[] { SamplingOwner.Manual, SamplingOwner.Paired, SamplingOwner.Mcp })
        {
            rule.Enable(60);
            Assert.Equal(TriggerDecision.None, rule.Check([a], 10, owner));
            Assert.Equal(TriggerDecision.None, rule.Disable(owner));
        }
        rule.Enable(60);
        Assert.Equal(TriggerDecision.Start, rule.Check([b], 0, SamplingOwner.None));
        Assert.Equal(TriggerDecision.Stop, rule.Disable(SamplingOwner.Application));
        Assert.Equal(TriggerDecision.None, rule.Check([b], 2, SamplingOwner.None));
    }

    [Fact]
    public async Task 旧片段删除被占用不重复生成已落盘的快捷标记()
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("ng-locked-");
        try
        {
            var store = new ClipStore(folder.FullName);
            var at = DateTimeOffset.UtcNow;
            var old = store.SaveFile(new(at, Marker.Stutter, [new(new(at))]));
            System.IO.File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
            var confirmed = new List<bool>();
            var queue = new PeerClipWriter((_, _, saved) => confirmed.Add(saved));
            using (System.IO.File.OpenRead(old))
                await queue.Write(store, [new(at, Marker.PeerStutter, [new(new(at))])], 1);
            await queue.Write(store, [], 1);
            var kept = store.History();
            Assert.Single(kept);
            Assert.Equal(Marker.PeerStutter, ClipStore.Read(kept[0].FullName).Kind);
            Assert.Equal([true], confirmed.ToArray());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task 回读内容不符不确认且不重写原文件()
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("ng-check-");
        try
        {
            var store = new ClipStore(folder.FullName);
            var at = DateTimeOffset.UtcNow;
            var confirmed = new List<bool>();
            var queue = new PeerClipWriter((_, _, saved) => confirmed.Add(saved),
                (s, clip) => s.SaveFile(clip with { Kind = Marker.Stutter }));
            await queue.Write(store, [new(at, Marker.PeerStutter, [new(new(at))])], 1);
            await queue.Write(store, [], 1);
            Assert.Single(store.History());
            Assert.Equal([false], confirmed.ToArray());
            Assert.Equal(0, queue.Count);
        }
        finally { folder.Delete(true); }
    }
}
