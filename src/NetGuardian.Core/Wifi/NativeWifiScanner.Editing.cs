using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace NetGuardian.Core.Wifi;

public interface ISavedWifiEditor
{
    Task<bool> SetAutoConnectAsync(string name, string ssid, bool automatic, CancellationToken token);
    Task ForgetAsync(string name, string ssid, CancellationToken token);
}

public sealed partial class NativeWifiScanner : ISavedWifiEditor
{
    public Task<bool> SetAutoConnectAsync(string name, string ssid, bool automatic, CancellationToken token) =>
        Task.Run(() => EditProfile(name, ssid, automatic, token), token);

    public Task ForgetAsync(string name, string ssid, CancellationToken token) =>
        Task.Run(() => EditProfile(name, ssid, null, token), token);

    // 返回实际写入前的系统模式，供本地保存失败时恢复。删除仅按精确名称操作。
    private static bool EditProfile(string name, string ssid, bool? automatic, CancellationToken token)
    {
        var result = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (result != ErrorSuccess) throw new Win32Exception((int)result);
        try
        {
            var matches = new List<(Guid Id, string Xml, uint Flags)>();
            foreach (var adapter in EnumerateInterfaces(handle))
            {
                var id = adapter.InterfaceGuid;
                var names = GetSavedProfileNames(handle, id, out result) ?? throw new Win32Exception((int)result);
                foreach (var candidate in names.Where(SavedWifiProfileImporter.IsImportableProfileName))
                {
                    token.ThrowIfCancellationRequested();
                    var xml = ReadProfileXml(handle, id, candidate, out result, out var flags)
                        ?? throw new Win32Exception((int)result);
                    if (candidate == name || ParseProfileXml(candidate, xml)?.Ssid == ssid)
                        matches.Add((id, xml, flags));
                }
            }
            if (matches.Count != 1) throw new InvalidOperationException("未找到唯一的 Windows 网络配置，请检查无线网卡和同名网络。");
            var (interfaceId, original, scope) = matches[0];
            var previous = ValidateTarget(name, ssid, original, scope);
            token.ThrowIfCancellationRequested();
            if (automatic is null)
            {
                result = WlanDeleteProfile(handle, ref interfaceId, name, IntPtr.Zero);
                if (result != ErrorSuccess) throw new Win32Exception((int)result);
                return previous;
            }
            if (automatic == previous) return previous;
            var updated = WithConnectionMode(original, automatic.Value);
            result = WlanSetProfile(handle, ref interfaceId, scope, updated, null, true, IntPtr.Zero, out _);
            if (result != ErrorSuccess) throw new Win32Exception((int)result);
            var readBack = ReadProfileXml(handle, interfaceId, name, out result, out _);
            if (readBack is null || ParseProfileXml(name, readBack) is not { } profile
                || profile.Ssid != ssid || profile.AutoConnect != automatic)
                throw new InvalidOperationException("无法核实 Windows 自动连接设置，请重新扫描。");
            return previous;
        }
        finally { WlanCloseHandle(handle, IntPtr.Zero); }
    }

    internal static bool ValidateTarget(string name, string ssid, string xml, uint flags)
    {
        // 仅允许普通的所有用户配置和当前用户配置，拒绝组策略、临时配置及多 SSID 配置。
        var root = XElement.Parse(xml);
        var ns = root.Name.Namespace;
        if (flags is not (0 or 2) || !SavedWifiProfileImporter.IsImportableProfileName(name)
            || root.Element(ns + "name")?.Value != name || root.Elements(ns + "SSIDConfig").Count() != 1
            || root.Element(ns + "SSIDConfig")!.Elements(ns + "SSID").Count() != 1
            || ParseProfileXml(name, xml) is not { } saved || saved.Ssid != ssid || saved.AutoConnect is null)
            throw new InvalidOperationException("Windows 网络配置已变化、受策略管理或无法安全修改，请重新扫描。");
        return saved.AutoConnect.Value;
    }

    internal static string WithConnectionMode(string xml, bool automatic)
    {
        var root = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        var ns = root.Name.Namespace;
        root.Elements(ns + "connectionMode").Single().Value = automatic ? "auto" : "manual";
        return root.ToString(SaveOptions.DisableFormatting);
    }

    [DllImport("wlanapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint WlanDeleteProfile(IntPtr handle, ref Guid interfaceGuid, string name, IntPtr reserved);
}
