namespace NetGuardian.Core.Wifi;

public interface INativeWifiConnector
{
    uint? LastNativeError => null;
    bool ConnectionFailureIsFinal => false;
    string? LastConnectionFailure => null;
    bool TryConnectProfile(string profileName, CancellationToken cancellationToken = default);
    bool TryConnectProfile(string profileName, string? adapterName, Func<bool> beforeWrite, CancellationToken token) =>
        adapterName is null && beforeWrite() && TryConnectProfile(profileName, token);
}
