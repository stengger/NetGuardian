using System.Security.Cryptography;
using System.Text.Json;
using NetGuardian.Core.Models;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Runtime;

/// <summary>只保存本进程最近一次尝试的时间和汇总，不将可回退的运行候选当作新证据。</summary>
public sealed record GuardianWifiInventory(
    DateTimeOffset CheckedAtUtc, bool Success, string? ConfigurationStamp = null,
    int ReadableProfiles = 0, int Candidates = 0, int MissingCredentials = 0,
    int UnavailableCredentials = 0, int UnverifiedCredentials = 0, int InactivePortals = 0)
{
    // 与引擎最终复核一致，歧义 SSID 不能自动连接，共用一个 Windows 配置也不能算两条独立路径。
    public static IReadOnlyList<WifiProfile> Configured(AppSettings settings)
    {
        var excluded = settings.ExcludedWifiSsids.ToHashSet(StringComparer.Ordinal);
        return settings.Profiles.GroupBy(p => p.Ssid, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .Where(p => p.ParticipatesInRecovery && !string.IsNullOrWhiteSpace(p.Ssid) && !excluded.Contains(p.Ssid)
                && !string.IsNullOrWhiteSpace(p.ConnectionProfileName)
                && !SavedWifiProfileImporter.IsTemporaryVerifyProfileName(p.ConnectionProfileName))
            .GroupBy(p => p.ConnectionProfileName, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    // 只对照会影响盘点的配置。CredentialSaved 是磁盘旧标记，Guardian 会按盘点结果覆盖它。
    internal static string Stamp(AppSettings settings)
    {
        var payload = new
        {
            Profiles = settings.Profiles.Select(p => new
            {
                p.Ssid, p.ConnectionProfileName, p.Enabled, p.AutoConnect, p.Priority, p.MinSignalPercent,
                Portal = p.PortalAuth is not { Enabled: true } auth ? null : new
                {
                    auth.Mode, auth.CredentialId, auth.Ready, auth.Paused, auth.CanAutoAuthenticate,
                    auth.AllowedOrigin, auth.AllowedLoginPath, auth.AllowedSubmitOrigin, auth.AllowedSubmitPath,
                    auth.AllowInsecureHttp, auth.FillStrategy, auth.UsernameSelector, auth.PasswordSelector,
                    auth.SubmitSelector, auth.UsernameFieldName, auth.PasswordFieldName, auth.FixedSelectValues
                }
            }),
            Excluded = settings.ExcludedWifiSsids.Order(StringComparer.Ordinal)
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));
    }

    public static GuardianWifiInventory Capture(AppSettings settings, WifiProfileInventory inventory, DateTimeOffset now,
        Func<string, PortalCredentialFileState> inspect)
    {
        if (!inventory.Success || settings.Source?.ReadOnly == true) return new(now, false);
        var names = inventory.Names.ToHashSet(StringComparer.Ordinal);
        var readable = settings.Profiles.Select(p => p.ConnectionProfileName).Distinct(StringComparer.Ordinal).Count(names.Contains);
        var candidates = Configured(settings).Where(p => names.Contains(p.ConnectionProfileName)).ToArray();
        int missing = 0, unavailable = 0, unverified = 0, inactive = 0;
        foreach (var profile in candidates)
        {
            if (profile.PortalAuth is not { Enabled: true } portal) continue;
            if (portal.Mode == PortalAuthMode.CredentialsForm && !PortalAuthConfig.IsValidCredentialId(portal.CredentialId))
            {
                missing++;
                continue;
            }
            if (!portal.CanAutoAuthenticate || !Enum.IsDefined(portal.Mode))
            {
                inactive++;
                continue;
            }
            if (portal.Mode == PortalAuthMode.OneClickConsent) continue;
            switch (inspect(portal.CredentialId!))
            {
                case PortalCredentialFileState.Missing: missing++; break;
                case PortalCredentialFileState.Present: unverified++; break;
                default: unavailable++; break;
            }
        }
        return new(now, true, Stamp(settings), readable, candidates.Length, missing, unavailable, unverified, inactive);
    }
}

/// <summary>每分钟盘点一次。运行时保留最近可用的 Windows 清单，体检只使用最后一次盘点结果。</summary>
public sealed class GuardianInventoryTracker
{
    private WifiProfileInventory _available = new(false, []);
    public GuardianWifiInventory? Latest { get; private set; }

    public void Apply(AppSettings settings) =>
        WifiProfileAvailability.Apply(settings.Profiles, Volatile.Read(ref _available));

    public async Task RefreshAsync(AppSettings settings, IWifiClient wifi, Func<string, PortalCredentialFileState> inspect,
        CancellationToken token)
    {
        var startedAt = DateTimeOffset.UtcNow;
        try
        {
            var inventory = await wifi.GetProfileInventoryAsync(token);
            token.ThrowIfCancellationRequested();
            if (inventory.Success) Volatile.Write(ref _available, inventory);
            Latest = GuardianWifiInventory.Capture(settings, inventory, startedAt, inspect);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            Latest = new(startedAt, false);
        }
    }
}
