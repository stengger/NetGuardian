using System.Net;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Portal;

public enum PortalVerificationStatus
{
    Verified,
    CredentialMissing,
    WifiNotConnected,
    AlreadyOnlineNotVerified,
    EntryNotFound,
    AuthenticationFailed,
    RouteChanged,
    InternetNotVerified
}

public sealed record PortalVerificationResult(
    PortalVerificationStatus Status,
    string? Detail = null,
    PortalAuthConfig? VerifiedConfig = null)
{
    public bool Verified => Status == PortalVerificationStatus.Verified;
}

/// <summary>
/// 网页自动认证向导试登校验：仅当执行了真实表单/放行提交且同一无线出口公网复测通过后，才允许标记为就绪。
/// 已直接联网时不会跳过真实提交伪造就绪状态。
/// </summary>
public static class PortalAuthVerification
{
    public static async Task<PortalVerificationResult> VerifyAsync(
        IWifiClient wifi,
        IConnectivityTester connectivityTester,
        IPortalAuthenticator portalAuthenticator,
        IPortalCredentialStore credentialStore,
        MonitorPolicy policySnapshot,
        string ssid,
        PortalAuthConfig draft,
        PortalCredential? newCredential,
        Uri? knownEntryUri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wifi);
        ArgumentNullException.ThrowIfNull(connectivityTester);
        ArgumentNullException.ThrowIfNull(portalAuthenticator);
        ArgumentNullException.ThrowIfNull(credentialStore);
        ArgumentNullException.ThrowIfNull(policySnapshot);
        ArgumentNullException.ThrowIfNull(draft);

        PortalCredential? effectiveCredential = newCredential;
        if (draft.Mode == PortalAuthMode.CredentialsForm && effectiveCredential is null)
        {
            if (string.IsNullOrWhiteSpace(draft.CredentialId)
                || !credentialStore.TryLoad(draft.CredentialId, out effectiveCredential)
                || effectiveCredential is null)
            {
                return new PortalVerificationResult(PortalVerificationStatus.CredentialMissing);
            }
        }

        var diagnostics = await wifi.GetAdapterDiagnosticsAsync(cancellationToken).ConfigureAwait(false);
        var connection = await wifi.GetConnectionInfoAsync(cancellationToken).ConfigureAwait(false);
        if (!connection.ReadSucceeded || !connection.Connected || !RecoveryPlanner.SsidEquals(connection.Ssid, ssid))
        {
            return new PortalVerificationResult(PortalVerificationStatus.WifiNotConnected);
        }

        var before = await connectivityTester.RunFullCheckAsync(policySnapshot, ssid, diagnostics, cancellationToken).ConfigureAwait(false);
        if (before.Ok)
        {
            // 当前网络已经可直接上网，未执行真实门户提交，不能将新配置标为就绪或解除暂停。
            return new PortalVerificationResult(PortalVerificationStatus.AlreadyOnlineNotVerified);
        }

        var entryUri = before.PortalEntryUri ?? knownEntryUri;
        if (entryUri is null)
        {
            return new PortalVerificationResult(PortalVerificationStatus.EntryNotFound);
        }

        IPAddress.TryParse(before.Ipv4, out var wifiAddress);
        var authResult = await portalAuthenticator.AuthenticateAsync(
            new PortalAuthRequest(ssid, draft, entryUri, wifiAddress, before.WifiInterfaceIndex),
            effectiveCredential,
            cancellationToken).ConfigureAwait(false);

        if (authResult.Outcome != PortalAuthOutcome.Submitted)
        {
            return new PortalVerificationResult(PortalVerificationStatus.AuthenticationFailed, authResult.Detail);
        }

        var afterDiagnostics = await wifi.GetAdapterDiagnosticsAsync(cancellationToken).ConfigureAwait(false);
        var after = await connectivityTester.RunFullCheckAsync(policySnapshot, ssid, afterDiagnostics, cancellationToken).ConfigureAwait(false);
        var afterConnection = await wifi.GetConnectionInfoAsync(cancellationToken).ConfigureAwait(false);
        var sameRoute = afterConnection.ReadSucceeded
            && afterConnection.Connected
            && RecoveryPlanner.SsidEquals(afterConnection.Ssid, ssid)
            && string.Equals(afterConnection.AdapterName, connection.AdapterName, StringComparison.OrdinalIgnoreCase);

        if (!sameRoute)
        {
            return new PortalVerificationResult(PortalVerificationStatus.RouteChanged);
        }

        if (!after.Ok)
        {
            return new PortalVerificationResult(PortalVerificationStatus.InternetNotVerified, $"{after.State} · {after.Summary}");
        }

        draft.LastAuthenticatedAt = DateTimeOffset.Now;
        draft.LastFailureSummary = null;
        return new PortalVerificationResult(PortalVerificationStatus.Verified, VerifiedConfig: draft);
    }
}
