using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace NetGuardian.Core.PeerDiagnostics;

public enum CoordinatorFailureKind
{
    Unknown,
    InvalidInvitation,
    Timeout,
    TlsFailure,
    ProxyError,
    NetworkUnreachable,
    InviteExpired,
    ClockSkew,
    DuplicateDevice,
    InviteConsumed,
    PairingRejected,
    PairingFailed,
    TrustRevoked,
    LocalStorageError,
    RateLimited,
    ResponseFormatError
}

public sealed record CoordinatorFailureInfo(
    CoordinatorFailureKind Kind,
    string ErrorType,
    string? InnerType,
    HttpRequestError? HttpError,
    SocketError? SocketError,
    string? ApiErrorCode)
{
    public bool IsTransientTransport => Kind is CoordinatorFailureKind.Timeout or CoordinatorFailureKind.NetworkUnreachable;

    /// <summary>生成不含地址、邀请串、代理参数或凭据的脱敏诊断日志行。</summary>
    public string FormatLogLine(string stage)
    {
        var safeStage = CoordinatorFailureClassifier.SanitizeStage(stage);
        var safeApiCode = CoordinatorFailureClassifier.SanitizeApiCode(ApiErrorCode);
        var inner = string.IsNullOrWhiteSpace(InnerType) ? "none" : InnerType;
        var httpErr = HttpError?.ToString() ?? "none";
        var sockErr = SocketError?.ToString() ?? "none";
        return $"[PeerDiagnostics] coordinator_failed stage={safeStage} kind={Kind} errorType={ErrorType} innerType={inner} httpError={httpErr} socketError={sockErr} apiCode={safeApiCode}";
    }
}

/// <summary>统一分类协调节点连接与配对异常，确保客户端重试判定、界面提示与脱敏日志保持一致。</summary>
public static class CoordinatorFailureClassifier
{
    private static readonly HashSet<string> KnownApiErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin_unauthorized", "unauthorized", "pair_revoked", "pair_not_found",
        "invite_not_found_or_expired", "invite_expired", "invite_full", "invite_consumed",
        "duplicate_device", "pairing_rejected", "sas_mismatch", "token_lost",
        "clock_skew", "replay_detected", "missing_replay_headers", "rate_limited",
        "empty_body", "invalid_json", "payload_too_large", "persistence_failed",
        "bad_request", "forbidden", "conflict", "gone", "internal_server_error"
    };

    private static readonly HashSet<string> KnownStages = new(StringComparer.OrdinalIgnoreCase)
    {
        "parse", "pair", "reconnect", "sync", "direct_host", "direct_caller", "revoke"
    };

    public static string SanitizeStage(string? stage) =>
        !string.IsNullOrWhiteSpace(stage) && KnownStages.Contains(stage.Trim()) ? stage.Trim().ToLowerInvariant() : "unknown";

    public static string SanitizeApiCode(string? apiCode)
    {
        if (string.IsNullOrWhiteSpace(apiCode)) return "none";
        var trimmed = apiCode.Trim();
        return KnownApiErrorCodes.Contains(trimmed) ? trimmed.ToLowerInvariant() : "other";
    }

    public static CoordinatorFailureInfo Classify(Exception ex)
    {
        var errorType = ex.GetType().Name;
        var innerType = ex.InnerException?.GetType().Name;
        var httpEx = Find<HttpRequestException>(ex);
        var socketEx = Find<SocketException>(ex);
        var apiEx = Find<CoordinatorApiException>(ex);
        var httpError = httpEx?.HttpRequestError;
        var socketError = socketEx?.SocketErrorCode;
        var apiCode = apiEx?.ErrorCode;

        if (ex is FormatException)
            return Build(CoordinatorFailureKind.InvalidInvitation);

        if (ex is UnauthorizedAccessException)
            return Build(CoordinatorFailureKind.TrustRevoked);

        if (ex is AuthenticationException)
        {
            var kind = apiCode switch
            {
                "invite_not_found_or_expired" or "invite_expired" => CoordinatorFailureKind.InviteExpired,
                "clock_skew" => CoordinatorFailureKind.ClockSkew,
                "duplicate_device" => CoordinatorFailureKind.DuplicateDevice,
                "invite_full" or "invite_consumed" => CoordinatorFailureKind.InviteConsumed,
                "pairing_rejected" or "sas_mismatch" => CoordinatorFailureKind.PairingRejected,
                _ => CoordinatorFailureKind.PairingFailed
            };
            return Build(kind);
        }

        if (apiEx != null)
        {
            if (apiEx.StatusCode == HttpStatusCode.TooManyRequests || string.Equals(apiCode, "rate_limited", StringComparison.OrdinalIgnoreCase))
                return Build(CoordinatorFailureKind.RateLimited);
            if (string.Equals(apiCode, "clock_skew", StringComparison.OrdinalIgnoreCase))
                return Build(CoordinatorFailureKind.ClockSkew);
            if (apiCode is "pair_revoked" or "pair_not_found" or "unauthorized")
                return Build(CoordinatorFailureKind.TrustRevoked);
        }

        if (httpEx != null)
        {
            if (httpEx.HttpRequestError == HttpRequestError.SecureConnectionError || Find<AuthenticationException>(httpEx) != null)
                return Build(CoordinatorFailureKind.TlsFailure);
            if (httpEx.HttpRequestError == HttpRequestError.ProxyTunnelError)
                return Build(CoordinatorFailureKind.ProxyError);
            if (Find<TimeoutException>(httpEx) != null || socketError == SocketError.TimedOut)
                return Build(CoordinatorFailureKind.Timeout);
            return Build(CoordinatorFailureKind.NetworkUnreachable);
        }

        if (ex is TimeoutException ||
            (ex is OperationCanceledException && (Find<TimeoutException>(ex) != null || ex is TaskCanceledException)))
            return Build(CoordinatorFailureKind.Timeout);

        if (socketEx != null)
            return Build(socketError == SocketError.TimedOut
                ? CoordinatorFailureKind.Timeout
                : CoordinatorFailureKind.NetworkUnreachable);

        if (ex is InvalidDataException or JsonException)
            return Build(CoordinatorFailureKind.ResponseFormatError);

        if (ex is IOException or CryptographicException)
            return Build(CoordinatorFailureKind.LocalStorageError);

        if (apiEx != null)
            return Build(CoordinatorFailureKind.PairingFailed);

        return Build(CoordinatorFailureKind.Unknown);

        CoordinatorFailureInfo Build(CoordinatorFailureKind kind) =>
            new(kind, errorType, innerType, httpError, socketError, apiCode);
    }

    public static bool IsTransientPairingTransportError(Exception ex, CancellationToken callerToken)
    {
        if (callerToken.IsCancellationRequested) return false;
        return Classify(ex).IsTransientTransport;
    }

    private static T? Find<T>(Exception? ex) where T : Exception
    {
        var depth = 0;
        while (ex != null && depth++ < 8)
        {
            if (ex is T matched) return matched;
            ex = ex.InnerException;
        }
        return null;
    }
}

/// <summary>生成严格白名单化的运行期诊断日志，不含地址、主机名、邀请串、令牌、密钥、代理参数或样本内容。</summary>
public static class CoordinatorLogEvents
{
    public static string SyncDegraded(CoordinatorFailureInfo info, int failures, long elapsedMs, long? lastOkAgeMs, int? retryAfterSeconds) =>
        $"[PeerDiagnostics] sync_degraded kind={info.Kind} failures={failures} elapsedMs={Math.Max(0, elapsedMs)} lastOkAgeMs={(lastOkAgeMs.HasValue ? Math.Max(0, lastOkAgeMs.Value).ToString() : "none")} retryAfterSec={(retryAfterSeconds.HasValue ? retryAfterSeconds.Value.ToString() : "none")} errorType={info.ErrorType} httpError={info.HttpError?.ToString() ?? "none"} socketError={info.SocketError?.ToString() ?? "none"} apiCode={CoordinatorFailureClassifier.SanitizeApiCode(info.ApiErrorCode)}";

    public static string SyncStillDegraded(CoordinatorFailureInfo info, int failures, long outageMs, long? lastOkAgeMs, int? retryAfterSeconds) =>
        $"[PeerDiagnostics] sync_still_degraded kind={info.Kind} failures={failures} outageMs={Math.Max(0, outageMs)} lastOkAgeMs={(lastOkAgeMs.HasValue ? Math.Max(0, lastOkAgeMs.Value).ToString() : "none")} retryAfterSec={(retryAfterSeconds.HasValue ? retryAfterSeconds.Value.ToString() : "none")} apiCode={CoordinatorFailureClassifier.SanitizeApiCode(info.ApiErrorCode)}";

    public static string SyncRecovered(int priorFailures, long outageMs, long elapsedMs) =>
        $"[PeerDiagnostics] sync_recovered priorFailures={priorFailures} outageMs={Math.Max(0, outageMs)} elapsedMs={Math.Max(0, elapsedMs)}";

    public static string LeaseExpired(int failures, long? lastOkAgeMs) =>
        $"[PeerDiagnostics] lease_expired failures={failures} lastOkAgeMs={(lastOkAgeMs.HasValue ? Math.Max(0, lastOkAgeMs.Value).ToString() : "none")}";

    public static string SummaryDropped(int total, int valid, int rejected, int replayed) =>
        $"[PeerDiagnostics] summary_dropped total={total} valid={valid} rejected={rejected} replayed={replayed}";

    public static string DirectAttemptFailed(bool host, CoordinatorFailureInfo info) =>
        $"[PeerDiagnostics] direct_failed role={(host ? "host" : "caller")} kind={info.Kind} errorType={info.ErrorType} socketError={info.SocketError?.ToString() ?? "none"}";
}
