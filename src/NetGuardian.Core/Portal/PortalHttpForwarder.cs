using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Portal;

internal sealed record PortalForwardedRequest(
    string Method,
    Uri Url,
    IReadOnlyDictionary<string, string> Headers,
    string? PostData);

internal sealed record PortalForwardedResponse(
    bool Allowed,
    int StatusCode,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    byte[] Body,
    string? BlockReason = null);

/// <summary>
/// 严格执行网页认证请求的白名单过滤、占位符凭据替换和脱敏响应判定。
/// 与浏览器隔离运行，确保未授权的外发请求与凭据篡改均在网络发送前被阻断。
/// </summary>
internal sealed class PortalHttpForwarder
{
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly HashSet<string> SkippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Connection", "Proxy-Connection", "Transfer-Encoding", "Accept-Encoding"
    };

    private sealed record SubmissionOutcomeSnapshot(
        int StatusCode,
        PortalAuthOutcome? RejectionOutcome,
        string? FailureDetail);

    private readonly PortalAuthConfig _config;
    private readonly HttpClient _httpClient;
    private readonly Func<Uri, Uri>? _uriMapper;
    private readonly IReadOnlyDictionary<string, string> _markerToRealValue;
    private readonly string? _usernameFieldName;
    private readonly string? _passwordFieldName;
    private readonly bool _inspectOnly;
    private int _blockedRequests;
    private int _submitSlot;
    private int _submitIssued;
    private int _authorizationChanged;
    internal Func<CancellationToken, Task<bool>>? AuthorizeSubmission { get; init; }
    internal Action? SubmissionStarted { get; init; }
    private int _submitTargetBlocked;
    private int _payloadTransformed;
    private int _tlsOrTransportFailed;
    private string? _failureDetail;
    private SubmissionOutcomeSnapshot? _submissionOutcome;

    public PortalHttpForwarder(
        PortalAuthConfig config,
        HttpClient httpClient,
        IReadOnlyDictionary<string, string>? markerToRealValue = null,
        bool inspectOnly = false,
        Func<Uri, Uri>? uriMapper = null)
    {
        _config = config;
        _httpClient = httpClient;
        _markerToRealValue = markerToRealValue ?? new Dictionary<string, string>(StringComparer.Ordinal);
        _usernameFieldName = config.UsernameFieldName;
        _passwordFieldName = config.PasswordFieldName;
        _inspectOnly = inspectOnly;
        _uriMapper = uriMapper;
    }

    public int BlockedRequests => Volatile.Read(ref _blockedRequests);
    public bool SubmitAttempted => Volatile.Read(ref _submitIssued) != 0;
    public bool AuthorizationChanged => Volatile.Read(ref _authorizationChanged) != 0;
    public bool SubmitCompleted => Volatile.Read(ref _submissionOutcome) is not null;
    public bool SubmitTargetBlocked => Volatile.Read(ref _submitTargetBlocked) != 0;
    public bool PayloadTransformed => Volatile.Read(ref _payloadTransformed) != 0;
    public bool TlsOrTransportFailed => Volatile.Read(ref _tlsOrTransportFailed) != 0;
    public int? LastSubmitStatusCode => Volatile.Read(ref _submissionOutcome)?.StatusCode;
    public PortalAuthOutcome? RejectionOutcome => Volatile.Read(ref _submissionOutcome)?.RejectionOutcome;
    public string? FailureDetail => Volatile.Read(ref _submissionOutcome)?.FailureDetail ?? Volatile.Read(ref _failureDetail);

    public async Task<PortalForwardedResponse> ForwardAsync(PortalForwardedRequest request, CancellationToken token)
    {
        var uri = request.Url;
        if (!uri.IsAbsoluteUri || uri.UserInfo.Length > 0
            || !(uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                 || (_config.AllowInsecureHttp && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))))
        {
            Interlocked.Increment(ref _blockedRequests);
            return Denied("不允许的协议或非法请求地址。");
        }

        var method = request.Method.ToUpperInvariant();
        var isSubmission = method is "POST" or "PUT" or "PATCH";

        if (_inspectOnly && isSubmission)
        {
            Interlocked.Increment(ref _blockedRequests);
            return Denied("探测阶段禁止提交表单。");
        }

        if (isSubmission)
        {
            // 每轮对同一认证站点最多放行一次提交请求。先快速拒绝已提交后的额外请求。
            if (Volatile.Read(ref _submitSlot) != 0)
            {
                Interlocked.Increment(ref _blockedRequests);
                return Denied("本轮认证已发出过提交请求，阻断额外上传。");
            }

            if (!_config.MatchesSubmitUri(uri))
            {
                Interlocked.Increment(ref _blockedRequests);
                Volatile.Write(ref _submitTargetBlocked, 1);
                var detail = RecordFailureDetail($"提交目标与已验证配置不符：{PortalDiscoveryResult.SanitizeUri(uri)}");
                return Denied(detail);
            }
        }
        else if (method is not ("GET" or "HEAD"))
        {
            Interlocked.Increment(ref _blockedRequests);
            return Denied($"不支持的请求方法：{method}");
        }
        else
        {
            if (!IsAllowedReadOrigin(uri))
            {
                Interlocked.Increment(ref _blockedRequests);
                return Denied($"已拦截跨站静态资源或跳转：{PortalDiscoveryResult.SanitizeUri(uri)}");
            }
        }

        string? outgoingBody = request.PostData;
        string? outgoingContentType = GetHeader(request.Headers, "Content-Type");

        if (isSubmission && _markerToRealValue.Count > 0)
        {
            if (!TrySubstituteMarkers(outgoingContentType, request.PostData, out var replacedBody, out var normalizedType))
            {
                Volatile.Write(ref _payloadTransformed, 1);
                Interlocked.Increment(ref _blockedRequests);
                var detail = RecordFailureDetail("页面在提交前变换或破坏了凭据字段，已终止自动登录。");
                return Denied(detail);
            }
            outgoingBody = replacedBody;
            outgoingContentType = normalizedType;
        }

        if (isSubmission && Interlocked.CompareExchange(ref _submitSlot, 1, 0) != 0)
        {
            // 并发到达的第二个提交请求在白名单和替换校验后被原子门阻断；名额一经占用不再归还。
            Interlocked.Increment(ref _blockedRequests);
            return Denied("本轮认证已发出过提交请求，阻断额外上传。");
        }

        var targetUri = _uriMapper is not null ? _uriMapper(uri) : uri;
        using var message = new HttpRequestMessage(new HttpMethod(method), targetUri);

        foreach (var (name, value) in request.Headers)
        {
            if (SkippedRequestHeaders.Contains(name)) continue;
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
            message.Headers.TryAddWithoutValidation(name, value);
        }

        if (isSubmission && outgoingBody is not null)
        {
            var mediaType = ExtractMediaType(outgoingContentType) ?? "application/x-www-form-urlencoded";
            message.Content = new StringContent(outgoingBody, Encoding.UTF8, mediaType);
        }

        try
        {
            if (isSubmission)
            {
                // 独占提交名额后再复核。等待期间到达的重复请求、撤权或取消都不能绕过检查。
                if (AuthorizeSubmission is not null && !await AuthorizeSubmission(token))
                {
                    Interlocked.Increment(ref _blockedRequests);
                    Volatile.Write(ref _authorizationChanged, 1);
                    return Denied("自动认证许可或网络已变化，未发送表单。");
                }
                token.ThrowIfCancellationRequested();
                Volatile.Write(ref _submitIssued, 1);
                SubmissionStarted?.Invoke();
            }
            using var response = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            var body = await ReadBoundedBytesAsync(response.Content, MaxResponseBytes, token);
            var responseHeaders = new List<KeyValuePair<string, string>>();
            string? responseContentType = null;
            foreach (var h in response.Headers)
            {
                if (h.Key.Equals("Location", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var v in h.Value) responseHeaders.Add(new KeyValuePair<string, string>(h.Key, v));
                }
            }
            foreach (var h in response.Content.Headers)
            {
                if (h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var v in h.Value)
                    {
                        responseContentType ??= v;
                        responseHeaders.Add(new KeyValuePair<string, string>(h.Key, v));
                    }
                }
            }
            if (!responseHeaders.Any(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
                responseHeaders.Add(new KeyValuePair<string, string>("Content-Type", "text/plain; charset=utf-8"));

            if (isSubmission)
            {
                // 先完成拒绝/到期判定，再一次性原子发布提交结果，避免轮询线程提前读到未完成的 RejectionOutcome。
                var (rejection, rejectionDetail) = AnalyzeSubmissionResponse(response.StatusCode, body, responseContentType);
                Volatile.Write(ref _submissionOutcome, new SubmissionOutcomeSnapshot(
                    (int)response.StatusCode,
                    rejection,
                    rejectionDetail));
            }

            return new PortalForwardedResponse(true, (int)response.StatusCode, responseHeaders, body);
        }
        catch (HttpRequestException ex)
        {
            Volatile.Write(ref _tlsOrTransportFailed, 1);
            var detail = RecordFailureDetail(ex.InnerException is AuthenticationException
                ? "门户证书校验失败。"
                : $"门户网络请求失败：{ex.Message}");
            return Denied(detail);
        }
        catch (TaskCanceledException) when (!token.IsCancellationRequested)
        {
            var detail = RecordFailureDetail("门户请求超时。");
            return Denied(detail);
        }
    }

    private bool IsAllowedReadOrigin(Uri uri)
    {
        if (!PortalAuthConfig.TryNormalizeOrigin(_config.AllowedOrigin, _config.AllowInsecureHttp, out var loginOrigin))
            return false;
        var currentOrigin = PortalAuthConfig.FormatOrigin(uri);
        if (string.Equals(currentOrigin, loginOrigin, StringComparison.OrdinalIgnoreCase)) return true;

        if (!string.IsNullOrWhiteSpace(_config.AllowedSubmitOrigin)
            && PortalAuthConfig.TryNormalizeOrigin(_config.AllowedSubmitOrigin, _config.AllowInsecureHttp, out var submitOrigin)
            && string.Equals(currentOrigin, submitOrigin, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private bool TrySubstituteMarkers(string? contentType, string? postData, out string replacedBody, out string normalizedType)
    {
        replacedBody = postData ?? "";
        normalizedType = contentType ?? "application/x-www-form-urlencoded";
        var mediaType = ExtractMediaType(contentType);
        if (string.IsNullOrEmpty(postData)) return false;

        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            normalizedType = "application/json";
            return TrySubstituteJson(postData, out replacedBody);
        }

        if (mediaType is null || string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            normalizedType = "application/x-www-form-urlencoded";
            return TrySubstituteForm(postData, out replacedBody);
        }

        return false;
    }

    private bool TrySubstituteForm(string postData, out string replacedBody)
    {
        replacedBody = "";
        var pairs = ParseFormUrlEncoded(postData);
        var matchedMarkers = new HashSet<string>(StringComparer.Ordinal);
        var updated = new List<KeyValuePair<string, string>>(pairs.Count);

        foreach (var (key, value) in pairs)
        {
            var newValue = value;
            var exactMatched = false;

            foreach (var (marker, realValue) in _markerToRealValue)
            {
                if (string.Equals(value, marker, StringComparison.Ordinal))
                {
                    if (!IsExpectedFieldName(key, marker)) return false;
                    newValue = realValue;
                    matchedMarkers.Add(marker);
                    exactMatched = true;
                    break;
                }

                if (value.Contains(marker, StringComparison.Ordinal))
                    return false;
            }

            if (!exactMatched && value.Contains("ng-user-", StringComparison.Ordinal)) return false;
            if (!exactMatched && value.Contains("ng-password-", StringComparison.Ordinal)) return false;

            updated.Add(new KeyValuePair<string, string>(key, newValue));
        }

        if (matchedMarkers.Count != _markerToRealValue.Count) return false;
        replacedBody = string.Join("&", updated.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        return true;
    }

    private bool TrySubstituteJson(string postData, out string replacedBody)
    {
        replacedBody = "";
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(postData);
        }
        catch (JsonException)
        {
            return false;
        }

        if (root is not JsonObject obj) return false;
        var matchedMarkers = new HashSet<string>(StringComparer.Ordinal);
        if (!VisitJsonObject(obj, matchedMarkers)) return false;
        if (matchedMarkers.Count != _markerToRealValue.Count) return false;

        replacedBody = obj.ToJsonString();
        return true;
    }

    private bool VisitJsonObject(JsonObject obj, HashSet<string> matchedMarkers)
    {
        foreach (var kv in obj.ToList())
        {
            if (kv.Value is JsonValue val && val.TryGetValue<string>(out var str))
            {
                foreach (var (marker, realValue) in _markerToRealValue)
                {
                    if (string.Equals(str, marker, StringComparison.Ordinal))
                    {
                        if (!IsExpectedFieldName(kv.Key, marker)) return false;
                        obj[kv.Key] = realValue;
                        matchedMarkers.Add(marker);
                        goto NextKey;
                    }
                    if (str.Contains(marker, StringComparison.Ordinal)) return false;
                }
            }
            else if (kv.Value is JsonObject childObj)
            {
                if (!VisitJsonObject(childObj, matchedMarkers)) return false;
            }
            NextKey:;
        }
        return true;
    }

    private bool IsExpectedFieldName(string actualKey, string marker)
    {
        if (marker.StartsWith("ng-user-", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(_usernameFieldName))
            return string.Equals(actualKey, _usernameFieldName, StringComparison.Ordinal);
        if (marker.StartsWith("ng-password-", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(_passwordFieldName))
            return string.Equals(actualKey, _passwordFieldName, StringComparison.Ordinal);
        return true;
    }

    private string RecordFailureDetail(string detail)
    {
        return Interlocked.CompareExchange(ref _failureDetail, detail, null) ?? detail;
    }

    private static (PortalAuthOutcome? Outcome, string? Detail) AnalyzeSubmissionResponse(
        HttpStatusCode statusCode,
        byte[] body,
        string? contentType)
    {
        var text = PortalResponseClassifier.DecodeBodyText(body, contentType);
        var classified = PortalResponseClassifier.ClassifyText(text);
        if (classified == PortalAuthOutcome.AccountExpired)
        {
            return (PortalAuthOutcome.AccountExpired, "门户返回套餐到期或欠费提示，已暂停自动提交。");
        }

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            || classified == PortalAuthOutcome.CredentialsRejected)
        {
            return (PortalAuthOutcome.CredentialsRejected, $"门户拒绝登录（HTTP {(int)statusCode}），已暂停自动提交。");
        }

        return (null, null);
    }

    private static List<KeyValuePair<string, string>> ParseFormUrlEncoded(string query)
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (var segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = segment.IndexOf('=');
            if (idx < 0)
            {
                result.Add(new KeyValuePair<string, string>(DecodeFormComponent(segment), ""));
            }
            else
            {
                result.Add(new KeyValuePair<string, string>(
                    DecodeFormComponent(segment[..idx]),
                    DecodeFormComponent(segment[(idx + 1)..])));
            }
        }
        return result;
    }

    private static string DecodeFormComponent(string value) =>
        Uri.UnescapeDataString(value.Replace('+', ' '));

    private static string? GetHeader(IReadOnlyDictionary<string, string> headers, string name) =>
        headers.FirstOrDefault(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static string? ExtractMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return null;
        return MediaTypeHeaderValue.TryParse(contentType, out var parsed)
            ? parsed.MediaType
            : contentType.Split(';', 2)[0].Trim();
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token);
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        var remaining = maxBytes;
        while (remaining > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), token);
            if (read == 0) break;
            ms.Write(buffer, 0, read);
            remaining -= read;
        }
        return ms.ToArray();
    }

    private static PortalForwardedResponse Denied(string reason) =>
        new(false, 0, [], [], reason);
}
