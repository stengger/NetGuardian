using System.ComponentModel;
using System.Runtime.InteropServices;
using NetGuardian.App.Presentation;
using Xunit;

namespace NetGuardian.App.Tests;

// 不注册真实跟踪。布局数值来自本机 Windows SDK 10.0.26100 x64 头文件。
public sealed class NetworkEventTraceTests
{
    [Fact]
    public void 只读已核实的八类收发事件且按负载进程过滤()
    {
        var ptr = Marshal.AllocHGlobal(64);
        try
        {
            var at = DateTimeOffset.UtcNow;
            Marshal.Copy(new byte[64],0,ptr,64);
            Marshal.WriteInt32(ptr, 0, 1234);
            Marshal.WriteInt32(ptr, 4, 54000);
            var record = new NetworkEventTrace.Event
            {
                Provider = NetworkEventTrace.Provider, Version = 0, Data = ptr, Length = 64,
                Time = at.ToFileTime()
            };
            var received = new List<NetworkSendReceive>();
            foreach (ushort id in new ushort[] {10,11,26,27,42,43,58,59})
            {
                record.Id = id;
                Assert.True(NetworkEventTrace.Decode(in record, 1234, received.Add));
                Assert.Equal(new NetworkSendReceive(at,1234,id,54000),received.Last());
                Assert.True(NetworkEventTrace.Decode(in record, 999, received.Add));
            }
            Assert.Equal(8,received.Count);
            record.Id = 14;
            Assert.True(NetworkEventTrace.Decode(in record, null, received.Add));
            record.Id = 10;
            record.Version = 1;
            Assert.False(NetworkEventTrace.Decode(in record, null, received.Add));
            record.Version = 0;
            record.Length = 7;
            Assert.False(NetworkEventTrace.Decode(in record, null, received.Add));
            record.Length = 64;
            record.Time = -1;
            Assert.False(NetworkEventTrace.Decode(in record, null, received.Add));
            record.Provider = Guid.NewGuid();
            Assert.True(NetworkEventTrace.Decode(in record, null, received.Add));
            Assert.Equal(8,received.Count);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    [Fact]
    public void 对照系统接口布局只按发布架构解释记录()
    {
        Assert.Equal(112, Marshal.SizeOf<NetworkEventTrace.Event>());
        Assert.Equal(86, Marshal.OffsetOf<NetworkEventTrace.Event>("Length").ToInt32());
        Assert.Equal(96, Marshal.OffsetOf<NetworkEventTrace.Event>("Data").ToInt32());
        Assert.Equal(448, Marshal.SizeOf<NetworkEventTrace.Input>());
        Assert.Equal(424, Marshal.OffsetOf<NetworkEventTrace.Input>("OnRecord").ToInt32());
        Assert.Equal(88, Marshal.OffsetOf<NetworkEventTrace.Properties>("Lost").ToInt32());
        Assert.Equal(100, Marshal.OffsetOf<NetworkEventTrace.Properties>("RealTimeLost").ToInt32());
        Assert.Equal(116, Marshal.OffsetOf<NetworkEventTrace.Properties>("NameOffset").ToInt32());
    }

    [Theory]
    [InlineData(5, 0, 0, 0)]
    [InlineData(183, 0, 0, 0)]
    [InlineData(0, 5, 0, 1)]
    [InlineData(0, 0, 5, 1)]
    public void 创建失败不能停别人的会话且中途失败只停自己的跟踪(int start, int enable, int open, int stops)
    {
        var stub = new Stub(start, enable, open);
        var ex = Assert.Throws<Win32Exception>(() => new NetworkEventTrace(_=>{}, null, stub));
        Assert.Equal(start != 0 ? start : enable != 0 ? enable : open, ex.NativeErrorCode);
        Assert.Equal(stops,stub.Stops);
        // 先准备读取端，再启用提供程序。只有启用失败这一种情况已打开读取句柄。
        Assert.Equal(enable != 0 ? 1 : 0, stub.Closed);
    }

    [Fact]
    public async Task 丢事件失效且重复释放只关闭一次并收回工作线程()
    {
        var stub = new Stub(0,0,0);
        var trace = new NetworkEventTrace(_=>{},null,stub);
        try
        {
            Assert.True(stub.Consuming.Wait(3000));
            Assert.True(trace.Healthy());
            stub.Lost = 2;
            Assert.False(trace.Healthy());
            stub.Lost = 0;
            Assert.False(trace.Healthy());
        }
        finally { await trace.DisposeAsync(); }
        await trace.DisposeAsync();
        Assert.Equal(1,stub.Stops);
        Assert.Equal(1,stub.Closed);
        Assert.True(trace.StoppedCleanly);
    }

    [Fact]
    public async Task 停止失败且消费端未返回时会限时退出并报告失败()
    {
        var stub = new Stub(0,0,0) { StopError = 5 };
        var trace = new NetworkEventTrace(_ => { }, null, stub);
        var closing = trace.DisposeAsync().AsTask();
        try
        {
            await closing.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(trace.StoppedCleanly);
            Assert.True(trace.Lost);
            Assert.Equal(1, stub.Stops);
            Assert.Equal(1, stub.Closed);
        }
        finally { stub.Release(); await closing; }
    }

    [Fact]
    public async Task 读取异常结束不得把缺口报为完整()
    {
        var stub = new Stub(0,0,0) { ReadError = 5 };
        var trace = new NetworkEventTrace(_ => { }, null, stub);
        await trace.DisposeAsync();
        Assert.True(trace.Lost);
        Assert.True(trace.StoppedCleanly);
    }

    [Theory]
    [InlineData(10, "127.0.0.1", "127.0.0.1")]
    [InlineData(11, "127.0.0.1", "127.0.0.1")]
    [InlineData(26, "::ffff:127.0.0.1", "::ffff:127.0.0.1")]
    [InlineData(27, "::1", "::1")]
    [InlineData(42, "127.0.0.1", "127.0.0.1")]
    [InlineData(43, "127.0.0.1", "127.0.0.1")]
    [InlineData(58, "::1", "::1")]
    [InlineData(59, "::1", "::1")]
    public void 只有完整端点才可分类且只取网络字节序的本地代理连接(int id,string local,string remote)
    {
        var t = DateTimeOffset.UtcNow;
        var data = new byte[64];
        var ip = System.Net.IPAddress.Parse(local);
        var other = System.Net.IPAddress.Parse(remote);
        var length = ip.GetAddressBytes().Length;
        bool send = id is 10 or 26 or 42 or 58;
        (send ? other : ip).GetAddressBytes().CopyTo(data,8);
        (send ? ip : other).GetAddressBytes().CopyTo(data,8+length);
        int ports = 8+2*length;
        data[ports+(send?0:2)] = 0x12;
        data[ports+(send?1:3)] = 0x34;
        data[ports+(send?2:0)] = 0xab;
        data[ports+(send?3:1)] = 0xcd;
        data[0] = 42;
        data[4] = 99;
        var ptr = Marshal.AllocHGlobal(64);
        try
        {
            Marshal.Copy(data,0,ptr,64);
            var e = new NetworkEventTrace.Event { Time = t.ToFileTime(), Id=(ushort)id, Data=ptr,
                Provider=NetworkEventTrace.Provider, Length=(ushort)(ports+4) };
            var observations = new List<NetworkSendReceive>();
            var map = new TrafficMap(t, [], [new(42, ip, 0xabcd, other, 0x1234)]);
            Assert.True(NetworkEventTrace.Decode(in e,null,observations.Add,map));
            Assert.Equal(NetGuardian.Core.PeerDiagnostics.TrafficScope.Loopback, observations[0].Path.Scope);
            Assert.Equal(id < 42, observations[0].Path.Proxy);
            e.Length--;
            Assert.True(NetworkEventTrace.Decode(in e,null,observations.Add,map));
            Assert.Equal(default,observations[1].Path);
            Assert.Equal(99u,observations[1].Bytes);
            e.Length=8;
            Assert.True(NetworkEventTrace.Decode(in e,null,observations.Add,map));
            Assert.Equal(default,observations[2].Path);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private sealed class Stub(int start, int enable, int open) : NetworkEventTrace.INative
    {
        private readonly ManualResetEventSlim _stop = new();
        internal ManualResetEventSlim Consuming { get; } = new();
        public int Stops, Closed;
        public uint Lost, ReadError, StopError;
        public void Release() => _stop.Set();
        public uint Start(out ulong handle, string name, ref NetworkEventTrace.Properties props)
        {
            Assert.StartsWith("NetGuardian-",name);
            Assert.Equal(256u,props.Mode);
            Assert.Equal(120u,props.NameOffset);
            handle=4;
            return (uint)start;
        }
        public uint Enable(ulong handle) { Assert.Equal(4ul,handle);return (uint)enable; }
        public ulong Open(ref NetworkEventTrace.Input log)
        {
            if (open != 0) throw new Win32Exception(open);
            Assert.NotEqual(0,log.OnRecord);
            return 9;
        }
        public uint Process(ulong reader)
        {
            Assert.Equal(9ul,reader);
            Consuming.Set();
            Assert.True(_stop.Wait(6000));
            return ReadError;
        }
        public uint Control(ulong handle, ref NetworkEventTrace.Properties props, uint code)
        {
            Assert.Equal(4ul,handle);
            if (code == 1) { Stops++; if (StopError != 0) return StopError; _stop.Set(); }
            props.Lost = Lost;
            return 0;
        }
        public uint Close(ulong reader) {Assert.Equal(9ul,reader);Closed++;return 0;}
    }
}
