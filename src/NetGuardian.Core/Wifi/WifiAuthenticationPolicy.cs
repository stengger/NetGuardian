using System;

namespace NetGuardian.Core.Wifi;

public enum WifiAuthKind
{
    Open,
    WpaPersonal,
    Wpa2Personal,
    Wpa3Personal,
    Unsupported
}

/// <summary>统一判定无线认证类型、密码有效性及 Windows WLAN XML 映射，禁止静默降级或跨层规则漂移。</summary>
public static class WifiAuthenticationPolicy
{
    public static WifiAuthKind Classify(string? authentication, bool? isSecure = null)
    {
        var text = authentication?.Trim() ?? string.Empty;

        // 显式拦截暂不支持直接生成配置文件的认证类型（含 OWE / Enhanced Open / 企业网 / 802.1X / WEP / 共享密钥）。
        if (ContainsAny(text, "OWE", "Enhanced Open", "增强型开放", "增强开放",
            "Enterprise", "企业", "802.1X", "802.1x", "EAP", "WPA3ENT", "WEP", "Shared", "WPA-None"))
        {
            return WifiAuthKind.Unsupported;
        }

        // 原生 WLAN 枚举中纯 "WPA" / "WPA2" / "WPA3" 对应企业 802.1X（非 PSK/SAE 个人模式）。
        if (text.Equals("WPA", StringComparison.OrdinalIgnoreCase)
            || text.Equals("WPA2", StringComparison.OrdinalIgnoreCase)
            || text.Equals("WPA3", StringComparison.OrdinalIgnoreCase))
        {
            return WifiAuthKind.Unsupported;
        }

        var looksOpen = text.Equals("Open", StringComparison.OrdinalIgnoreCase)
            || text.Equals("开放", StringComparison.OrdinalIgnoreCase)
            || text.Equals("开放式", StringComparison.OrdinalIgnoreCase)
            || text.Equals("None", StringComparison.OrdinalIgnoreCase)
            || text.Equals("无", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Open-None", StringComparison.OrdinalIgnoreCase);

        if (isSecure == false)
        {
            return string.IsNullOrEmpty(text) || looksOpen ? WifiAuthKind.Open : WifiAuthKind.Unsupported;
        }

        if (looksOpen)
        {
            // 若底层明确标记已加密但认证字段写着 Open（例如 WEP/OWE 变形），拒绝当成明文开放网络。
            return isSecure == true ? WifiAuthKind.Unsupported : WifiAuthKind.Open;
        }

        if (text.Contains("WPA3", StringComparison.OrdinalIgnoreCase)
            && ContainsAny(text, "SAE", "Personal", "个人", "PSK"))
        {
            return WifiAuthKind.Wpa3Personal;
        }

        if (text.Contains("WPA2", StringComparison.OrdinalIgnoreCase)
            && ContainsAny(text, "PSK", "Personal", "个人"))
        {
            return WifiAuthKind.Wpa2Personal;
        }

        if (text.Contains("WPA", StringComparison.OrdinalIgnoreCase)
            && ContainsAny(text, "PSK", "Personal", "个人"))
        {
            return WifiAuthKind.WpaPersonal;
        }

        return WifiAuthKind.Unsupported;
    }

    public static bool IsPasswordValid(WifiAuthKind kind, string? password) => kind switch
    {
        WifiAuthKind.Open => string.IsNullOrEmpty(password),
        WifiAuthKind.WpaPersonal or WifiAuthKind.Wpa2Personal or WifiAuthKind.Wpa3Personal =>
            !string.IsNullOrWhiteSpace(password),
        _ => false
    };

    public static (string XmlAuthentication, string XmlEncryption) GetXmlSecurity(WifiAuthKind kind) => kind switch
    {
        WifiAuthKind.Open => ("open", "none"),
        WifiAuthKind.WpaPersonal => ("WPAPSK", "AES"),
        WifiAuthKind.Wpa2Personal => ("WPA2PSK", "AES"),
        WifiAuthKind.Wpa3Personal => ("WPA3SAE", "AES"),
        _ => throw new NotSupportedException("不支持直接生成该无线认证类型的配置文件。")
    };

    private static bool ContainsAny(string text, params string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
