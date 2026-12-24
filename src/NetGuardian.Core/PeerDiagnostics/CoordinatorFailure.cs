using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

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
    LocalStorageError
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
        var safeStage = string.IsNullOrWhiteSpace(stage) ? "unknown" : stage;
        var safeApiCode = string.IsNullOrWhiteSpace(ApiErrorCode)
            ? "none"
            : CoordinatorRedaction.Sanitize(ApiErrorCode).Replace('\r', ' ').Replace('\n', ' ');
        var inner = string.IsNullOrWhiteSpace(InnerType) ? "none" : InnerType;
        var httpErr = HttpError?.ToString() ?? "none";
        var sockErr = SocketError?.ToString() ?? "none";
        return $"[PeerDiagnostics] coordinator_failed stage={safeStage} kind={Kind} errorType={ErrorType} innerType={inner} httpError={httpErr} socketError={sockErr} apiCode={safeApiCode}";
    }
}

/// <summary>统一分类协调节点连接与配对异常，确保客户端重试判定、界面提示与脱敏日志保持一致。</summary>
public static class CoordinatorFailureClassifier
{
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
