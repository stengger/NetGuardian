using System;
using System.Collections.Generic;
using System.Linq;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App.Presentation;

internal enum WifiConnectMode
{
    None,
    SavedProfile,
    DirectOpen,
    PromptCredential,
    UnsupportedSecurity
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
        bool? nearbyIsSecure = null,
        string? nearbyAuthentication = null)
    {
        var nearbyProfile = nearbySsid is null ? null : profiles.FirstOrDefault(profile => profile.Ssid == nearbySsid);
        var target = selected ?? nearbyProfile;
        var mode = WifiConnectMode.None;
        if (!busy)
        {
            if (target?.CredentialSaved == true)
            {
                mode = WifiConnectMode.SavedProfile;
            }
            else if (nearbySsid is not null)
            {
                if (nearbyAuthentication is not null)
                {
                    mode = WifiAuthenticationPolicy.Classify(nearbyAuthentication, nearbyIsSecure) switch
                    {
                        WifiAuthKind.Open => WifiConnectMode.DirectOpen,
                        WifiAuthKind.WpaPersonal or WifiAuthKind.Wpa2Personal or WifiAuthKind.Wpa3Personal => WifiConnectMode.PromptCredential,
                        _ => WifiConnectMode.UnsupportedSecurity
                    };
                }
                else
                {
                    mode = nearbyIsSecure == false ? WifiConnectMode.DirectOpen : WifiConnectMode.PromptCredential;
                }
            }
            else if (selected is not null)
            {
                mode = string.IsNullOrWhiteSpace(selected.Security)
                    ? WifiConnectMode.PromptCredential
                    : WifiAuthenticationPolicy.Classify(selected.Security) switch
                    {
                        WifiAuthKind.Open => WifiConnectMode.DirectOpen,
                        WifiAuthKind.WpaPersonal or WifiAuthKind.Wpa2Personal or WifiAuthKind.Wpa3Personal => WifiConnectMode.PromptCredential,
                        _ => WifiConnectMode.UnsupportedSecurity
                    };
            }
        }
        return new(
            target,
            mode is WifiConnectMode.SavedProfile or WifiConnectMode.DirectOpen or WifiConnectMode.PromptCredential,
            !busy && nearbySsid is not null && nearbyProfile is null,
            !busy && (selected is not null || nearbySsid is not null),
            mode);
    }

    internal static bool IsOpenSecurity(string? security) =>
        WifiAuthenticationPolicy.Classify(security) == WifiAuthKind.Open;
}
