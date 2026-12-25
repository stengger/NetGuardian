using System;
using System.Collections.Generic;
using System.Linq;
using NetGuardian.Core.Models;

namespace NetGuardian.App.Presentation;

internal enum WifiConnectMode
{
    None,
    SavedProfile,
    DirectOpen,
    PromptCredential
}

internal sealed record WifiActionAvailability(
    WifiProfile? ConnectTarget,
    bool CanConnect,
    bool CanAdd,
    bool CanEdit,
    WifiConnectMode ConnectMode = WifiConnectMode.None)
{
    public static WifiActionAvailability Create(
        IEnumerable<WifiProfile> profiles,
        WifiProfile? selected,
        string? nearbySsid,
        bool busy,
        bool? nearbyIsSecure = null)
    {
        var nearbyProfile = nearbySsid is null ? null : profiles.FirstOrDefault(profile => profile.Ssid == nearbySsid);
        var target = selected ?? nearbyProfile;
        var mode = WifiConnectMode.None;
        if (!busy)
        {
            if (target?.CredentialSaved == true)
                mode = WifiConnectMode.SavedProfile;
            else if (nearbySsid is not null)
                mode = nearbyIsSecure == false ? WifiConnectMode.DirectOpen : WifiConnectMode.PromptCredential;
            else if (selected is not null)
                mode = IsOpenSecurity(selected.Security) ? WifiConnectMode.DirectOpen : WifiConnectMode.PromptCredential;
        }
        return new(
            target,
            mode != WifiConnectMode.None,
            !busy && nearbySsid is not null && nearbyProfile is null,
            !busy && (selected is not null || nearbySsid is not null),
            mode);
    }

    internal static bool IsOpenSecurity(string? security) =>
        !string.IsNullOrWhiteSpace(security)
        && (security.Contains("Open", StringComparison.OrdinalIgnoreCase)
            || security.Contains("开放", StringComparison.OrdinalIgnoreCase)
            || security.Equals("None", StringComparison.OrdinalIgnoreCase));
}
