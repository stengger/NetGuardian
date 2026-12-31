using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Portal;

namespace NetGuardian.App.Presentation;

internal static class SelectedPortalPresentation
{
    public static string Status(WifiProfile? profile, Localizer text, DpapiPortalCredentialStore? store = null)
    {
        if (profile is null) return string.Empty;
        var config = profile.PortalAuth;
        // 选中网络只检查文件，不读取或解密账号密码。把缺失提示放在窄栏可见的开头。
        var file = config is { CanAutoAuthenticate: true, Mode: PortalAuthMode.CredentialsForm }
            ? store?.InspectFile(config.CredentialId!) : null;
        var message = Describe(config, text, file, store?.UsesMachineScope);
        return file is not null ? message : $"{text.T("PortalStatusLabel")} · {message}";
    }

    internal static string Configuration(PortalAuthConfig? config, Localizer text)
    {
        if (config is null) return text.T("PortalStatusUnconfigured");
        if (config.Paused) return string.Format(text.T("PortalStatusPaused"), config.PauseReason ?? "—");
        return string.Format(text.T(config.CanAutoAuthenticate ? "PortalConfigured" : "PortalStatusPending"),
            string.IsNullOrWhiteSpace(config.AllowedOrigin) ? "—" : config.AllowedOrigin);
    }

    internal static string Describe(PortalAuthConfig? config, Localizer text, PortalCredentialFileState? file = null,
        bool? machine = null, bool? loaded = null)
    {
        var status = Configuration(config, text);
        if (config is null || config.Paused) return status;
        var history = config.LastAuthenticatedAt is { } at
            ? string.Format(text.T("PortalPrevious"), at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))
            : text.T("PortalNoRecord");
        if (config.Mode == PortalAuthMode.OneClickConsent)
            return $"{status} · {text.T("PortalNoCredentials")} · {history}";

        var evidence = text.T(loaded switch
        {
            true => "PortalLoaded",
            false => "PortalLoadFailed",
            _ => file switch
            {
                PortalCredentialFileState.Missing => "PortalFileMissing",
                PortalCredentialFileState.Unavailable => "PortalFileUnavailable",
                PortalCredentialFileState.Present => "PortalFilePresent",
                _ => "PortalFileUnknown"
            }
        });
        var scope = machine is null ? "" : $" · {text.T(machine.Value ? "PortalShared" : "PortalPersonal")}";
        return $"{evidence}{scope} · {status} · {history} · {text.T("PortalMachineCheck")}";
    }
}
