namespace NetGuardian.Core.Wifi;

public interface INativeWifiProfileReader
{
    SavedWifiProfileInventory GetSavedProfiles(CancellationToken cancellationToken);
}
