using System;
using System.ComponentModel;
using System.Buffers.Binary;
using NetGuardian.Core.PeerDiagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace NetGuardian.App.Presentation;

// 端点仅在回调内用于分类。聚合器只接收时间、归属和计数类别。
internal readonly record struct NetworkSendReceive(DateTimeOffset At, int Pid, int Id, uint Bytes, TrafficPath Path = default);

internal interface ITrafficTrace : IAsyncDisposable
{
    bool Healthy(bool flush = false);
    bool StoppedCleanly { get; }
    bool Lost { get; }
}

internal sealed class NetworkEventTrace : ITrafficTrace
{
    internal static readonly Guid Provider = new("7dd42a49-5329-4832-8dfd-43d979153a88");
    private const uint Query = 0, Stop = 1, Flush = 3;
    private const uint ErrorCancelled = 1223, ClosePending = 7007;
    private readonly object _gate = new();
    private readonly INative _api;
    private readonly RecordCallback _callback;
    private readonly Task<uint> _reading;
    private readonly ulong _session, _reader;
    private readonly nint _name;
    private Task? _closing;
    private volatile bool _invalid;
    public bool StoppedCleanly { get; private set; }
    public bool Complete => _reading.IsCompleted;
    public bool Lost => _invalid;

    // 仅支持发行目标 win-x64。已逐一对照 SDK 中 EVENT_TRACE_PROPERTIES、
    // EVENT_TRACE_LOGFILEW、EVENT_RECORD 的 sizeof 和 offsetof。留出日志名和文件名的输出空间。
    [StructLayout(LayoutKind.Explicit, Size = 120 + 4096)]
    internal struct Properties
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(24)] public Guid Id;
        [FieldOffset(40)] public uint Clock;
        [FieldOffset(44)] public uint Flags;
        [FieldOffset(48)] public uint BufferKb;
        [FieldOffset(52)] public uint Minimum;
        [FieldOffset(56)] public uint Maximum;
        [FieldOffset(64)] public uint Mode;
        [FieldOffset(68)] public uint FlushSeconds;
        [FieldOffset(88)] public uint Lost;
        [FieldOffset(100)] public uint RealTimeLost;
        [FieldOffset(116)] public uint NameOffset;

        public static Properties Empty => new() { Size = (uint)Marshal.SizeOf<Properties>(), NameOffset = 120 };
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    internal struct Input
    {
        [FieldOffset(8)] public nint Name;
        [FieldOffset(28)] public uint Mode;
        [FieldOffset(424)] public nint OnRecord;
    }

    [StructLayout(LayoutKind.Explicit, Size = 112)]
    internal struct Event
    {
        [FieldOffset(16)] public long Time;
        [FieldOffset(24)] public Guid Provider;
        [FieldOffset(40)] public ushort Id;
        [FieldOffset(42)] public byte Version;
        [FieldOffset(86)] public ushort Length;
        [FieldOffset(96)] public nint Data;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RecordCallback(in Event record);

    // 返回 false 表示遇到不可可靠解读的收发事件，不能把它当成零流量。
    internal static bool Decode(in Event record, int? onlyPid, Action<NetworkSendReceive> receive, TrafficMap? map = null)
    {
        if (record.Provider != Provider || record.Id is not (10 or 11 or 26 or 27 or 42 or 43 or 58 or 59)) return true;
        // 版本 0 的前两个 UInt32 是负载 PID、size。内核投递线程的 PID 不能用来归属应用。
        if (record.Version != 0 || record.Data == 0 || record.Length < 8) return false;
        int pid = Marshal.ReadInt32(record.Data);
        if (onlyPid.HasValue && pid != onlyPid.Value) return true;
        uint bytes = unchecked((uint)Marshal.ReadInt32(record.Data, 4));
        if (record.Time <= 0 || record.Time > 2650467743999999999L) return false;
        if (bytes == 0) return true;
        var at = DateTimeOffset.FromFileTime(record.Time).ToUniversalTime();
        TrafficPath path = default;
        // v0 的两个地址始终为目标在前、来源在后。端口使用网络字节序。
        bool send = record.Id is 10 or 26 or 42 or 58;
        int width = record.Id is 26 or 27 or 58 or 59 ? 16 : 4;
        int ports = 8 + width * 2;
        if (record.Length >= ports + 4)
        {
            var local = TrafficAddress.Read(record.Data + 8 + (send ? width : 0),width);
            var remote = TrafficAddress.Read(record.Data + 8 + (send ? 0 : width),width);
            int localPort = BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(record.Data,ports + (send ? 2 : 0)));
            int remotePort = BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(record.Data,ports + (send ? 0 : 2)));
            path = TrafficMap.Resolve(map, at, pid, record.Id < 42, local, localPort, remote, remotePort);
        }
        receive(new(at, pid, record.Id, bytes, path));
        return true;
    }

    internal sealed record MapPair(TrafficMap? Current,TrafficMap? Previous)
    {
        public TrafficMap? For(long fileTime) => Current != null && fileTime >= Current.At.ToFileTime()
            ? Current : Previous;
    }
    internal volatile MapPair? Maps;

    public NetworkEventTrace(Action<NetworkSendReceive> receive, int? onlyPid = null, INative? api = null)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();
        if (onlyPid is <= 0) throw new ArgumentOutOfRangeException(nameof(onlyPid));
        _api = api ?? new Native();
        _callback = (in Event e) =>
        {
            if (_invalid) return;
            try { if (!Decode(in e, onlyPid, receive, Maps?.For(e.Time))) _invalid = true; }
            catch (Exception) { _invalid = true; } // 异常不得穿过非托管回调边界。
        };
        string name = "NetGuardian-" + Guid.NewGuid().ToString("N");
        var props = Properties.Empty;
        props.Id = Guid.NewGuid();
        props.Flags = 0x20000; // WNODE_FLAG_TRACED_GUID
        props.Clock = 1;       // QPC，ProcessTrace 负责转换为 UTC 文件时间
        props.Mode = 0x100;   // EVENT_TRACE_REAL_TIME_MODE，不写 ETL
        props.BufferKb = 64;
        props.Minimum = 32;
        props.Maximum = 128;
        props.FlushSeconds = 1;
        // 任何创建失败（包括名称冲突）均不接管或停止已有会话。
        Check(_api.Start(out _session, name, ref props));
        var opened = false;
        try
        {
            _name = Marshal.StringToHGlobalUni(name);
            var input = new Input
            {
                Name = _name, Mode = 0x10000100, // PROCESS_TRACE_MODE_EVENT_RECORD | REAL_TIME
                OnRecord = Marshal.GetFunctionPointerForDelegate(_callback)
            };
            _reader = _api.Open(ref input);
            opened = true;
            Check(_api.Enable(_session));
            _reading = Task.Factory.StartNew(() => _api.Process(_reader), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            var stop = Properties.Empty;
            _api.Control(_session, ref stop, Stop);
            if (opened) _api.Close(_reader);
            Marshal.FreeHGlobal(_name);
            throw;
        }
    }

    private static void Check(uint error)
    {
        if (error != 0) throw new Win32Exception(unchecked((int)error));
    }

    public bool Healthy(bool flush = false)
    {
        lock (_gate)
        {
            if (_closing != null || _reading.IsCompleted || _invalid) return false;
            var status = Properties.Empty;
            var code = _api.Control(_session, ref status, flush ? Flush : Query);
            if (code != 0 || status.Lost != 0 || status.RealTimeLost != 0) _invalid = true;
            return !_invalid;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_closing ??= Task.Run(CloseAsync));
    }

    private async Task CloseAsync()
    {
        var props = Properties.Empty;
        var stop = _api.Control(_session, ref props, Stop);
        if (stop != 0 || props.Lost != 0 || props.RealTimeLost != 0) _invalid = true;
        // 停止自有实时会话后排空已投递的缓冲区，异常时用消费句柄取消可能仍在等待的读取。
        var finished = stop == 0 &&
            await Task.WhenAny(_reading, Task.Delay(2500)).ConfigureAwait(false) == _reading;
        uint close = _api.Close(_reader);
        // CloseTrace 可以只返回“正在关闭”。读取线程迟迟不退出时报告清理失败，
        // 让读取任务在真正离开非托管回调后自行释放名称和委托。
        if (!_reading.IsCompleted &&
            await Task.WhenAny(_reading, Task.Delay(750)).ConfigureAwait(false) != _reading)
        {
            _invalid = true;
            _ = _reading.ContinueWith(_ => ReleaseReader(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return;
        }
        try
        {
            uint result = await _reading.ConfigureAwait(false);
            StoppedCleanly = stop == 0 && (close == 0 || close == ClosePending);
            if (!StoppedCleanly || !finished || result is not (0 or ErrorCancelled)) _invalid = true;
        }
        finally { ReleaseReader(); }
    }

    private void ReleaseReader()
    {
        GC.KeepAlive(_callback);
        Marshal.FreeHGlobal(_name);
    }

    internal interface INative
    {
        uint Start(out ulong session, string name, ref Properties props);
        uint Enable(ulong session);
        ulong Open(ref Input input);
        uint Process(ulong reader);
        uint Control(ulong session, ref Properties props, uint code);
        uint Close(ulong reader);
    }

    private sealed class Native : INative
    {
        public uint Start(out ulong session, string name, ref Properties props) =>
            StartTraceW(out session, name, ref props);
        public uint Enable(ulong session) =>
            EnableTraceEx2(session, in Provider, 1, 4, 0x30, 0, 3000, 0);
        public ulong Open(ref Input input)
        {
            var reader = OpenTraceW(ref input);
            return reader != ulong.MaxValue ? reader : throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        public uint Process(ulong reader) => ProcessTrace(ref reader, 1, 0, 0);
        public uint Control(ulong session, ref Properties props, uint code) =>
            ControlTraceW(session, 0, ref props, code);
        public uint Close(ulong reader) => CloseTrace(reader);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint StartTraceW(out ulong handle, string name, ref Properties props);
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern uint EnableTraceEx2(ulong handle, in Guid provider, uint code, byte level,
            ulong any, ulong all, uint timeout, nint parameters);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern ulong OpenTraceW(ref Input file);
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern uint ProcessTrace(ref ulong handle, uint count, nint start, nint end);
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern uint ControlTraceW(ulong handle, nint name, ref Properties props, uint code);
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern uint CloseTrace(ulong handle);
    }
}
