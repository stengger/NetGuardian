using System.Runtime.InteropServices;
using System.Text;

namespace NetGuardian.Core.Wifi;

public sealed partial class NativeWifiScanner
{
    public bool ConnectionFailureIsFinal { get; private set; }
    public string? LastConnectionFailure { get; private set; }

    public bool TryConnectProfile(string profileName, CancellationToken cancellationToken = default) =>
        TryConnectProfile(profileName, null, static () => true, cancellationToken);

    public bool TryConnectProfile(string profileName, string? adapterName, Func<bool> beforeWrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastNativeError = null;
        LastConnectionFailure = null;
        ConnectionFailureIsFinal = false;
        Guid target = default;
        if (adapterName is not null && !TryGetInterfaceGuid(adapterName, out target))
        {
            ConnectionFailureIsFinal = true;
            LastConnectionFailure = "无法确认原无线接口，未发出连接请求。";
            return false;
        }
        var result = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (result != ErrorSuccess) { LastNativeError = result; return false; }
        try
        {
            foreach (var wlanInterface in EnumerateInterfaces(handle, error => LastNativeError = error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var interfaceGuid = wlanInterface.InterfaceGuid;
                if (adapterName is not null && interfaceGuid != target) continue;
                var attempt = new WifiConnectionAttempt(interfaceGuid, profileName);
                WlanNotificationCallback callback = (ref WlanNotificationData notification, IntPtr _) =>
                {
                    if ((notification.NotificationSource & WlanNotificationSourceAcm) == 0
                        || notification.NotificationCode is not (9 or 10 or 11)
                        || notification.InterfaceGuid != interfaceGuid || notification.DataPtr == IntPtr.Zero
                        || notification.DataSize < Marshal.SizeOf<WlanConnectionNotificationHeader>()) return;
                    var data = Marshal.PtrToStructure<WlanConnectionNotificationHeader>(notification.DataPtr);
                    attempt.Observe(notification.NotificationSource, notification.NotificationCode,
                        notification.InterfaceGuid, data.ProfileName, data.ReasonCode);
                };
                var registrationResult = WlanRegisterNotification(handle, WlanNotificationSourceAcm, false,
                    callback, IntPtr.Zero, IntPtr.Zero, out _);
                var registered = registrationResult == ErrorSuccess;
                if (!registered)
                {
                    ConnectionFailureIsFinal = true;
                    LastConnectionFailure = $"Windows 无法监听无线连接结果（错误码 {registrationResult}），未发出连接请求。";
                    return false;
                }
                async Task StopAndWaitAsync()
                {
                    uint Disconnect()
                    {
                        var disconnectGuid = interfaceGuid;
                        return WlanDisconnect(handle, ref disconnectGuid, IntPtr.Zero);
                    }
                    LastConnectionFailure = await SettleConnectionAsync(attempt,
                        () => QueryInterfaceState(handle, interfaceGuid), Disconnect, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                try
                {
                    var parameters = new WlanConnectionParameters
                    {
                        ConnectionMode = 0,
                        ProfileName = profileName,
                        BssType = 1
                    };
                    if (!beforeWrite()) return false;
                    cancellationToken.ThrowIfCancellationRequested();
                    result = WlanConnect(handle, ref interfaceGuid, ref parameters, IntPtr.Zero);
                    if (result != ErrorSuccess) { LastNativeError = result; continue; }
                    LastNativeError = null;
                    ConnectionFailureIsFinal = true;
                    var outcome = attempt.WaitAsync(TimeSpan.FromSeconds(20), StopAndWaitAsync, cancellationToken).GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (outcome?.Connected == true) return true;
                    if (outcome is null)
                    {
                        LastConnectionFailure ??= "Windows 无线连接超时，未确认目标连接成功。";
                        return false;
                    }
                    if (QueryInterfaceState(handle, interfaceGuid) is not (0 or 1 or 2 or 4))
                        StopAndWaitAsync().GetAwaiter().GetResult();
                    LastConnectionFailure = DescribeConnectionFailure(outcome.ReasonCode) + LastConnectionFailure;
                    return false;
                }
                finally
                {
                    if (registered) WlanRegisterNotification(handle, 0, false, null, IntPtr.Zero, IntPtr.Zero, out _);
                    GC.KeepAlive(callback);
                }
            }
            return false;
        }
        finally { WlanCloseHandle(handle, IntPtr.Zero); }
    }

    internal static async Task<string?> SettleConnectionAsync(WifiConnectionAttempt attempt, Func<uint?> query,
        Func<uint> disconnect, TimeSpan timeout)
    {
        // WlanDisconnect 取消整个接口。只取消已收到本配置连接开始通知且仍在连接中的请求。
        // 接口已稳定、正断开、状态未知或已被其他配置接管时，不能再补发断开。
        uint? result = null;
        bool Settled()
        {
            var state = query();
            if (state is 0 or 1 or 2 or 4 || attempt.Superseded) return true;
            if (state is 5 or 6 or 7 && attempt.Started && result is null && !attempt.Superseded)
                result = disconnect();
            return false;
        }
        var settled = await WaitForDisconnectAsync(Settled, timeout).ConfigureAwait(false);
        if (attempt.Superseded) return "无线接口已由其他配置接管，停止本次连接收尾。";
        return settled ? null : result is null
            ? "无线连接收尾超时，接口状态或请求归属未确认，未发出断开。"
            : $"无线连接取消收尾超时，接口状态未确认（断开返回码 {result}）。";
    }

    // 清理阶段不能使用已取消的连接令牌，也不能因驱动长期处于中间态而无限持锁。
    internal static async Task<bool> WaitForDisconnectAsync(Func<bool> stopped, TimeSpan timeout)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (!stopped())
        {
            var remaining = timeout - started.Elapsed;
            if (remaining <= TimeSpan.Zero) return false;
            await Task.Delay(remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250))
                .ConfigureAwait(false);
        }
        return true;
    }

    public static string DescribeConnectionFailure(uint reasonCode)
    {
        if (reasonCode == 0) return "Windows 未能完成本次无线连接（原因码 0）。";
        var text = new StringBuilder(1024);
        return WlanReasonCodeToString(reasonCode, (uint)text.Capacity, text, IntPtr.Zero) == ErrorSuccess
            && !string.IsNullOrWhiteSpace(text.ToString())
            ? $"Windows 无线连接失败（原因码 {reasonCode}）：{text.ToString().Trim()}"
            : $"Windows 无线连接失败（原因码 {reasonCode}）。";
    }

    private static uint? QueryInterfaceState(IntPtr handle, Guid interfaceGuid)
    {
        var result = WlanQueryInterface(handle, ref interfaceGuid, 6, IntPtr.Zero, out var size, out var data, out _);
        try
        {
            if (result == 1168) return 0;
            return result == ErrorSuccess && data != IntPtr.Zero && size >= 4 ? (uint)Marshal.ReadInt32(data) : null;
        }
        finally { if (data != IntPtr.Zero) WlanFreeMemory(data); }
    }

    [DllImport("wlanapi.dll")]
    private static extern uint WlanDisconnect(IntPtr handle, ref Guid interfaceGuid, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(IntPtr handle, ref Guid interfaceGuid, uint opcode, IntPtr reserved,
        out uint dataSize, out IntPtr data, out uint opcodeType);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern uint WlanReasonCodeToString(uint reasonCode, uint bufferSize, StringBuilder buffer, IntPtr reserved);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionNotificationHeader
    {
        public uint ConnectionMode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProfileName;
        public Dot11Ssid Ssid;
        public uint BssType;
        [MarshalAs(UnmanagedType.Bool)] public bool SecurityEnabled;
        public uint ReasonCode;
        public uint Flags;
    }
}
