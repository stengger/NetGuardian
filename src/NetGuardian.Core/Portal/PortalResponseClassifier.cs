using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace NetGuardian.Core.Portal;

/// <summary>统一处理门户响应字符集解码与登录拒绝/套餐到期文本分类。</summary>
internal static partial class PortalResponseClassifier
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Gb18030;

    static PortalResponseClassifier()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Gb18030 = Encoding.GetEncoding("GB18030");
    }

    private static readonly string[] AccountExpiredMarkers =
    [
        "套餐到期", "账号已过期", "账户已过期", "套餐已过期", "已过期", "余额不足", "欠费", "停机",
        "账户已停用", "账号已停用", "account expired", "subscription expired", "overdue", "insufficient balance"
    ];

    // 仅匹配明确否定/失败语义，避免命中登录页静态提示（如“请输入用户名或密码”“忘记账号或密码”）。
    private static readonly string[] CredentialRejectedMarkers =
    [
        "密码错误", "密码不正确", "密码无效", "无效的密码",
        "用户名或密码错误", "用户名或密码不正确", "用户名或密码无效",
        "账号或密码错误", "账号或密码不正确", "账号或密码无效",
        "帐号或密码错误", "帐号或密码不正确", "帐号或密码无效",
        "用户名错误", "账号错误", "帐号错误", "用户不存在", "账号不存在", "帐号不存在",
        "认证失败", "登录失败", "登陆失败", "验证失败",
        "invalid password", "wrong password", "incorrect password",
        "invalid username", "invalid credentials", "authentication failed", "login failed", "auth failed"
    ];

    public static string DecodeBodyText(byte[] body, string? contentType)
    {
        if (body.Length == 0) return string.Empty;

        var charset = ExtractCharset(contentType);
        if (!string.IsNullOrWhiteSpace(charset))
        {
            if (IsUtf8Charset(charset))
            {
                return DecodeUtf8WithGbFallback(body);
            }

            if (IsChineseLegacyCharset(charset))
            {
                return Gb18030.GetString(body);
            }

            try
            {
                var declared = Encoding.GetEncoding(charset);
                return declared.GetString(body);
            }
            catch (ArgumentException)
            {
                // 声明了无法识别的字符集时回退到 UTF-8 / GB18030 探测。
            }
        }

        return DecodeUtf8WithGbFallback(body);
    }

    public static PortalAuthOutcome? ClassifyText(string? text, string? baselineText = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        foreach (var marker in AccountExpiredMarkers)
        {
            if (ContainsNewMarker(text, baselineText, marker))
                return PortalAuthOutcome.AccountExpired;
        }

        foreach (var marker in CredentialRejectedMarkers)
        {
            if (ContainsNewMarker(text, baselineText, marker))
                return PortalAuthOutcome.CredentialsRejected;
        }

        if (RejectedWordRegex().IsMatch(text)
            && (string.IsNullOrEmpty(baselineText) || !RejectedWordRegex().IsMatch(baselineText)))
        {
            return PortalAuthOutcome.CredentialsRejected;
        }

        return null;
    }

    private static bool ContainsNewMarker(string text, string? baselineText, string marker)
    {
        if (!text.Contains(marker, StringComparison.OrdinalIgnoreCase)) return false;
        return string.IsNullOrEmpty(baselineText) || !baselineText.Contains(marker, StringComparison.OrdinalIgnoreCase);
    }

    private static string DecodeUtf8WithGbFallback(byte[] body)
    {
        try
        {
            return StrictUtf8.GetString(body).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return Gb18030.GetString(body).TrimStart('\uFEFF');
        }
    }

    private static string? ExtractCharset(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return null;
        if (MediaTypeHeaderValue.TryParse(contentType, out var parsed) && !string.IsNullOrWhiteSpace(parsed.CharSet))
            return parsed.CharSet.Trim().Trim('"', '\'');

        var match = CharsetRegex().Match(contentType);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static bool IsUtf8Charset(string charset) =>
        charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
        || charset.Equals("utf8", StringComparison.OrdinalIgnoreCase);

    private static bool IsChineseLegacyCharset(string charset) =>
        charset.Equals("gb2312", StringComparison.OrdinalIgnoreCase)
        || charset.Equals("gbk", StringComparison.OrdinalIgnoreCase)
        || charset.Equals("gb18030", StringComparison.OrdinalIgnoreCase)
        || charset.Equals("gb_2312-80", StringComparison.OrdinalIgnoreCase)
        || charset.Equals("x-gbk", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\brejected\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RejectedWordRegex();

    [GeneratedRegex(@"charset\s*=\s*[""']?([A-Za-z0-9._-]+)[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CharsetRegex();
}
