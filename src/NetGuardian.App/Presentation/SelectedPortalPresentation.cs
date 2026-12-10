using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;

namespace NetGuardian.App.Presentation;

internal static class SelectedPortalPresentation
{
    public static string Status(WifiProfile? profile, Localizer localizer)
    {
        if (profile is null) return localizer.T("SelectProfileFirst");
        var config = profile.PortalAuth;
        var status = config is null ? localizer.T("PortalStatusUnconfigured")
            : config.Paused ? string.Format(localizer.T("PortalStatusPaused"), config.PauseReason ?? "—")
            : string.Format(localizer.T(config.CanAutoAuthenticate ? "PortalStatusReady" : "PortalStatusPending"), config.AllowedOrigin);
        return $"{localizer.T("PortalStatusLabel")}：{status}";
    }
}
