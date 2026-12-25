using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NetGuardian.Core.Wifi;

public sealed partial class NativeWifiScanner : INativeWifiProfileReader
{
    private static readonly UTF8Encoding StrictProfileSsidEncoding = new(false, true);

    public SavedWifiProfileInventory GetSavedProfiles(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess) return new(false, [], $"WlanOpenHandle 错误码 {openResult}");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint? enumerationError = null;
            var interfaces = EnumerateInterfaces(handle, error => enumerationError = error);
            cancellationToken.ThrowIfCancellationRequested();
            if (interfaces.Count == 0)
                return new(false, [], enumerationError is { } code
                    ? $"WlanEnumInterfaces 错误码 {code}" : "未找到无线接口。");

            var profiles = new List<SavedWifiProfile>();
            var readNames = new HashSet<string>(StringComparer.Ordinal);
            var skipped = new Dictionary<string, string>(StringComparer.Ordinal);
            string? listError = null;
            foreach (var wlanInterface in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var interfaceGuid = wlanInterface.InterfaceGuid;
                var names = GetSavedProfileNames(handle, interfaceGuid, out var listResult);
                if (names is null)
                {
                    listError ??= $"无法读取无线接口配置列表（WlanGetProfileList 错误码 {listResult}）。";
                    continue;
                }

                foreach (var name in names)
                {
                    if (!SavedWifiProfileImporter.IsImportableProfileName(name) || readNames.Contains(name)) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    var profile = ReadSavedProfile(handle, interfaceGuid, name, out var readResult);
                    if (profile is null)
                    {
                        skipped.TryAdd(name, readResult == ErrorSuccess
                            ? $"无线配置“{name}”缺少可解析的 SSID。"
                            : $"无法读取无线配置“{name}”（WlanGetProfile 错误码 {readResult}）。");
                        continue;
                    }

                    profiles.Add(profile);
                    readNames.Add(name);
                    skipped.Remove(name);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var warning = skipped.Values.FirstOrDefault() ?? listError;
            return profiles.Count == 0 && warning is not null
                ? new(false, [], warning, skipped.Count)
                : new(true, profiles, SkippedCount: skipped.Count, Warning: warning);
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    private static List<string>? GetSavedProfileNames(IntPtr handle, Guid interfaceGuid, out uint result)
    {
        result = WlanGetProfileList(handle, ref interfaceGuid, IntPtr.Zero, out var listPointer);
        try
        {
            if (result != ErrorSuccess || listPointer == IntPtr.Zero) return null;
            var count = Marshal.ReadInt32(listPointer);
            // 列表头包含条目数和当前索引，随后是定长的 WLAN_PROFILE_INFO 结构。
            var itemPointer = IntPtr.Add(listPointer, 2 * sizeof(uint));
            var itemSize = Marshal.SizeOf<WlanProfileInfo>();
            var names = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                names.Add(Marshal.PtrToStructure<WlanProfileInfo>(itemPointer).ProfileName);
                itemPointer = IntPtr.Add(itemPointer, itemSize);
            }

            return names;
        }
        finally
        {
            if (listPointer != IntPtr.Zero) WlanFreeMemory(listPointer);
        }
    }

    private static SavedWifiProfile? ReadSavedProfile(IntPtr handle, Guid interfaceGuid, string name, out uint result)
    {
        var xml = ReadProfileXml(handle, interfaceGuid, name, out result, out _);
        return xml is null ? null : ParseProfileXml(name, xml, interfaceGuid);
    }

    private static string? ReadProfileXml(IntPtr handle, Guid interfaceGuid, string name, out uint result, out uint flags)
    {
        // 不请求明文密钥。系统返回的受保护配置只在内存中处理。
        flags = 0;
        result = WlanGetProfile(handle, ref interfaceGuid, name, IntPtr.Zero, out var xmlPointer, ref flags, out _);
        try
        {
            if (result != ErrorSuccess || Marshal.PtrToStringUni(xmlPointer) is not { } xml) return null;
            return xml;
        }
        finally
        {
            if (xmlPointer != IntPtr.Zero) WlanFreeMemory(xmlPointer);
        }
    }

    internal static SavedWifiProfile? ParseProfileXml(string profileName, string xml, Guid? interfaceGuid = null)
    {
        XElement? root;
        try
        {
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
        }
        catch (XmlException)
        {
            return null;
        }

        if (root?.Name.LocalName != "WLANProfile") return null;
        var ns = root.Name.Namespace;
        var ssidElement = root.Element(ns + "SSIDConfig")?.Element(ns + "SSID");
        var ssidHex = ssidElement?.Element(ns + "hex")?.Value.Trim();
        var ssid = DecodeProfileSsid(ssidHex) ?? ssidElement?.Element(ns + "name")?.Value;
        if (string.IsNullOrWhiteSpace(ssid)) return null;

        var securityElement = root.Element(ns + "MSM")?.Element(ns + "security");
        var authEncryption = securityElement?.Element(ns + "authEncryption");
        var authentication = authEncryption?.Element(ns + "authentication")?.Value.Trim() ?? "";
        var encryption = authEncryption?.Element(ns + "encryption")?.Value.Trim() ?? "";
        var useOneX = string.Equals(authEncryption?.Element(ns + "useOneX")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)
            || securityElement?.Elements().Any(e => string.Equals(e.Name.LocalName, "OneX", StringComparison.OrdinalIgnoreCase)) == true;

        var displayAuthentication = ResolveProfileDisplayAuthentication(authentication, encryption, useOneX);
        bool? automatic = root.Element(ns + "connectionMode")?.Value.Trim() switch
        {
            "auto" => true,
            "manual" => false,
            _ => null
        };
        return new(profileName, ssid, displayAuthentication, automatic, interfaceGuid);
    }

    internal static string ResolveProfileDisplayAuthentication(string authentication, string encryption, bool useOneX)
    {
        if (useOneX)
        {
            return authentication.ToUpperInvariant() switch
            {
                "WPA" => "WPA-Enterprise",
                "WPA2" => "WPA2-Enterprise",
                "WPA3" or "WPA3ENT" => "WPA3-Enterprise",
                "WPA3ENT192" => "WPA3-Enterprise 192-bit",
                _ => string.IsNullOrWhiteSpace(authentication) ? "802.1X" : $"{authentication}-802.1X"
            };
        }

        if (authentication.Equals("OPEN", StringComparison.OrdinalIgnoreCase))
        {
            var hasEncryption = !string.IsNullOrWhiteSpace(encryption)
                && !encryption.Equals("none", StringComparison.OrdinalIgnoreCase);
            return hasEncryption ? $"Open-{encryption}" : "Open";
        }

        return authentication.ToUpperInvariant() switch
        {
            "WPAPSK" => "WPA-Personal",
            "WPA2PSK" => "WPA2-Personal",
            "WPA3SAE" => "WPA3-Personal",
            "OWE" => "OWE",
            "WPA" => "WPA-Enterprise",
            "WPA2" => "WPA2-Enterprise",
            "WPA3" or "WPA3ENT" => "WPA3-Enterprise",
            "WPA3ENT192" => "WPA3-Enterprise 192-bit",
            _ => authentication
        };
    }

    private static string? DecodeProfileSsid(string? hex)
    {
        if (hex is not { Length: > 0 and <= 64 }) return null;
        try
        {
            return StrictProfileSsidEncoding.GetString(Convert.FromHexString(hex));
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanGetProfileList(IntPtr clientHandle, ref Guid interfaceGuid,
        IntPtr reserved, out IntPtr profileList);

    [DllImport("wlanapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint WlanGetProfile(IntPtr clientHandle, ref Guid interfaceGuid, string profileName,
        IntPtr reserved, out IntPtr profileXml, ref uint flags, out uint grantedAccess);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanProfileInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string ProfileName;

        public uint Flags;
    }
}
