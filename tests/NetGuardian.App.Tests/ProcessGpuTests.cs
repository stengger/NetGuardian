using System.ComponentModel;
using NetGuardian.App.Presentation;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class ProcessGpuTests
{
    private const string Prefix = "pid_24_luid_0x00000000_0x00012345_phys_0_eng_2_engtype_";

    [Fact]
    public void 没有引擎名或无效进程号时不能报告峰值()
    {
        Assert.Null(ProcessGpu.Summarize(24, [(Prefix, 82), (Prefix + "#1", 99)]).Peak);
        Assert.Null(ProcessGpu.Summarize(0, [(Prefix.Replace("pid_24", "pid_0") + "3D", 100)]).Peak);
    }

    [Fact]
    public void 合并编解码只保留独立读数且同名引擎取峰值()
    {
        var value = ProcessGpu.Summarize(24,
        [
            (Prefix + "VideoCodec", 38), (Prefix + "videocodec#2", 41),
            (Prefix.Replace("phys_0", "phys_1") + "VideoCodec", 19),
            (Prefix.Replace("pid_24", "pid_241") + "VideoCodec", 93),
            (Prefix + "VideoCodec", 105), (Prefix + "VideoCodec", double.PositiveInfinity),
            (Prefix + "3D", 75)
        ]);
        Assert.Equal(41, value.Codec);
        Assert.Null(value.Encode);
        Assert.Null(value.Decode);
        Assert.Equal(75, value.Peak);
        var separate = ProcessGpu.Summarize(24, [(Prefix + "VideoDecode", 0), (Prefix + "VideoEncode", 12)]);
        Assert.Null(separate.Codec);
        Assert.Equal(0, separate.Decode);
        Assert.Equal(12, separate.Encode);
    }

    [Fact]
    public void 初始化失败和读数错误会释放且按退避重建()
    {
        long now = 0;
        var partial = new Query { PrimeResult = false };
        var failed = new Query { NextResult = () => throw new Win32Exception(5) };
        var good = new Query { NextResult = () => new(50, 30, 20) };
        var queue = new Queue<Query>([partial, failed, good]);
        using var gpu = new ProcessGpu(24, queue.Dequeue, () => now);
        Assert.Null(gpu.Read().Peak);
        Assert.Equal(1, partial.Closes);
        now = 2999;
        Assert.Null(gpu.Read().Peak);
        Assert.Equal(2, queue.Count);
        now = 3000;
        Assert.Null(gpu.Read().Peak);
        Assert.Equal(1, failed.Starts);
        now = 6000;
        Assert.Null(gpu.Read().Peak);
        Assert.Equal(1, failed.Closes);
        now = 11999;
        Assert.Null(gpu.Read().Peak);
        Assert.Single(queue);
        now = 12000;
        Assert.Null(gpu.Read().Peak);
        now = 15000;
        Assert.Equal(50, gpu.Read().Peak);
        Assert.Equal(24, good.Pid);
        good.NextResult = () => null;
        now = 18000;
        Assert.Null(gpu.Read().Peak);
        Assert.Equal(1, good.Closes);
        var last = new Query();
        queue.Enqueue(last);
        now = 21000;
        Assert.Null(gpu.Read().Peak);
        Assert.Equal(1, last.Starts);
        gpu.Dispose();
        gpu.Dispose();
        now += 60000;
        Assert.Null(gpu.Read().Peak);
        Assert.Equal(1, last.Closes);
    }

    [Fact]
    public void 持续无匹配进程才重建且实测零时保留通道()
    {
        long now = 0;
        var empty = new Query();
        var zero = new Query { NextResult = () => new(0, null, null) };
        var queue = new Queue<Query>([empty, zero]);
        using var gpu = new ProcessGpu(24, queue.Dequeue, () => now);
        for (int i = 0; i < 4; i++, now += 3000)
        {
            Assert.Null(gpu.Read().Peak);
            Assert.Equal(i == 3 ? 1 : 0, empty.Closes);
        }
        Assert.Null(gpu.Read().Peak);
        for (int i = 0; i < 6; i++)
        {
            now += 3000;
            Assert.Equal(0, gpu.Read().Peak);
            Assert.Null(gpu.Read().Codec);
        }
        Assert.Equal(0, zero.Closes);
    }

    [Fact]
    public void 反复缺少计数器时限制打开频率且不永久停用()
    {
        long now = 0;
        int attempts = 0;
        using var gpu = new ProcessGpu(24, () =>
        {
            attempts++;
            throw new EntryPointNotFoundException();
        }, () => now);
        foreach (var next in new long[] { 0, 3000, 9000, 21000, 45000, 93000, 153000, 213000 })
        {
            var before = attempts;
            now = next - 1;
            if (next > 0) Assert.Null(gpu.Read().Peak);
            Assert.Equal(before, attempts);
            now = next;
            Assert.Null(gpu.Read().Peak);
            Assert.Equal(before + 1, attempts);
        }
    }

    private sealed class Query : ProcessGpu.IQuery
    {
        public int Starts, Closes, Pid;
        public bool PrimeResult = true;
        public Func<ProcessGpu.Load?> NextResult = () => new ProcessGpu.Load();
        public bool Prime() { Starts++; return PrimeResult; }
        public ProcessGpu.Load? Next(int pid) { Pid = pid; return NextResult(); }
        public void Dispose() => Closes++;
    }
}
