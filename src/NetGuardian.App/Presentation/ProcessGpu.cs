using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NetGuardian.App.Presentation;

internal sealed class ProcessGpu(int pid) : IDisposable
{
    internal readonly record struct Load(double? Peak, double? Encode, double? Decode);
    private IntPtr _query, _counter;
    private bool _started;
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

    public Load Read()
    {
        if (!_started)
        {
            _started = true;
            if (PdhOpenQueryW(IntPtr.Zero, UIntPtr.Zero, out _query) != 0) return default;
            if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", UIntPtr.Zero, out _counter) != 0)
            {
                Dispose();
                return default;
            }
            PdhCollectQueryData(_query);
            return default;
        }
        if (_query == IntPtr.Zero || PdhCollectQueryData(_query) != 0) return default;
        const uint format = 0x200;
        uint size = 0;
        if (PdhGetFormattedCounterArrayW(_counter, format, ref size, out _, IntPtr.Zero) != MoreData ||
            size is 0 or > 4194304) return default;
        var data = Marshal.AllocHGlobal((int)size);
        try
        {
            var stride = Marshal.SizeOf<Item>();
            if (PdhGetFormattedCounterArrayW(_counter, format, ref size, out var count, data) != 0 ||
                count > size / stride) return default;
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

    // 跨物理适配器和同一引擎的重复实例均取峰值，不相加。
    internal static Load Summarize(int pid, IEnumerable<(string Name, double Value)> samples)
    {
        double? peak = null, encode = null, decode = null;
        string prefix = $"pid_{pid}_luid_";
        foreach (var (name, value) in samples)
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !double.IsFinite(value) ||
                value is < 0 or > 100) continue;
            int pos = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (pos < 0) continue;
            string engine = name[(pos + 9)..].Split('#')[0];
            peak = Math.Max(peak ?? 0, value);
            if (engine.Equals("VideoEncode", StringComparison.OrdinalIgnoreCase)) encode = Math.Max(encode ?? 0, value);
            if (engine.Equals("VideoDecode", StringComparison.OrdinalIgnoreCase)) decode = Math.Max(decode ?? 0, value);
        }
        return new(peak, encode, decode);
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }
}
