using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NetGuardian.App.Presentation;

internal sealed class ProcessGpu(int pid, Func<ProcessGpu.IQuery> create, Func<long> milliseconds) : IDisposable
{
    internal readonly record struct Load(double? Peak, double? Encode, double? Decode, double? Codec = null);
    internal interface IQuery : IDisposable
    {
        bool Prime();
        // null 表示查询失败。有效查询中没有选中进程的引擎时返回空读数。
        Load? Next(int pid);
    }

    public ProcessGpu(int pid) : this(pid, () => new WindowsQuery(), PeerSampler.TimestampMs) { }

    private IQuery? _query;
    private int _missing, _retryDelay = 3000;
    private long _retryAt;
    private bool _disposed;

    public Load Read()
    {
        if (_disposed || pid <= 0 || milliseconds() < _retryAt) return default;
        try
        {
            if (_query == null)
            {
                _query = create();
                if (!_query.Prime()) Withdraw();
                return default;
            }

            var sample = _query.Next(pid);
            if (sample == null || (sample.Value.Peak == null && ++_missing >= 3))
            {
                Withdraw();
                return default;
            }
            if (sample.Value.Peak != null)
            {
                _missing = 0;
                _retryDelay = 3000;
            }
            return sample.Value;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
            Win32Exception or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            Withdraw();
            return default;
        }
    }

    // 查询或实例可能在驱动重启时失效。持续无数据时最多每分钟尝试一次。
    private void Withdraw()
    {
        Release();
        _missing = 0;
        _retryAt = milliseconds() + _retryDelay;
        _retryDelay = Math.Min(60_000, _retryDelay * 2);
    }

    private void Release()
    {
        var query = _query;
        _query = null;
        query?.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        Release();
    }

    // 跨物理适配器和同一引擎的重复实例均取峰值，不相加。
    internal static Load Summarize(int pid, IEnumerable<(string Name, double Value)> samples)
    {
        if (pid <= 0) return default;
        double? peak = null, encode = null, decode = null, codec = null;
        string prefix = $"pid_{pid}_luid_";
        foreach (var (name, value) in samples)
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !double.IsFinite(value) ||
                value is < 0 or > 100) continue;
            int pos = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (pos <= prefix.Length) continue;
            string engine = name[(pos + 9)..].Split('#')[0];
            if (string.IsNullOrWhiteSpace(engine)) continue;
            peak = Math.Max(peak ?? 0, value);
            if (engine.Equals("VideoEncode", StringComparison.OrdinalIgnoreCase)) encode = Math.Max(encode ?? 0, value);
            if (engine.Equals("VideoDecode", StringComparison.OrdinalIgnoreCase)) decode = Math.Max(decode ?? 0, value);
            if (engine.Equals("VideoCodec", StringComparison.OrdinalIgnoreCase)) codec = Math.Max(codec ?? 0, value);
        }
        return new(peak, encode, decode, codec);
    }

    private sealed class WindowsQuery : IQuery
    {
        private IntPtr _query, _counter;
        private const uint MoreData = 0x800007D2;

        [DllImport("pdh.dll", ExactSpelling = true)]
        private static extern uint PdhOpenQueryW(IntPtr source, UIntPtr data, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, UIntPtr data, out IntPtr counter);
        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", ExactSpelling = true)]
        private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);
        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);

        [StructLayout(LayoutKind.Sequential)]
        private struct Item
        {
            public IntPtr Name;
            public uint Status;
            public double Value;
        }

        public bool Prime()
        {
            if (PdhOpenQueryW(IntPtr.Zero, UIntPtr.Zero, out var query) != 0) return false;
            _query = query;
            return PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", UIntPtr.Zero, out _counter) == 0
                && PdhCollectQueryData(query) == 0;
        }

        public Load? Next(int pid)
        {
            if (PdhCollectQueryData(_query) != 0) return null;
            const uint format = 0x200;
            uint size = 0;
            if (PdhGetFormattedCounterArrayW(_counter, format, ref size, out _, IntPtr.Zero) != MoreData ||
                size is 0 or > 4194304) return null;
            var data = Marshal.AllocHGlobal((int)size);
            try
            {
                var capacity = size;
                var stride = Marshal.SizeOf<Item>();
                if (PdhGetFormattedCounterArrayW(_counter, format, ref size, out var count, data) != 0 ||
                    size > capacity || count > capacity / stride) return null;
                return Summarize(pid, ReadItems());
                IEnumerable<(string, double)> ReadItems()
                {
                    for (int i = 0; i < count; i++)
                    {
                        var item = Marshal.PtrToStructure<Item>(data + i * stride);
                        if (item.Status is 0 or 1 && Marshal.PtrToStringUni(item.Name) is { } name)
                            yield return (name, item.Value);
                    }
                }
            }
            finally { Marshal.FreeHGlobal(data); }
        }

        public void Dispose()
        {
            if (_query != IntPtr.Zero) PdhCloseQuery(_query);
            _query = _counter = IntPtr.Zero;
        }
    }
}
