namespace NetGuardian.Core.Wifi;

public interface IWifiRadioController
{
    string? LastRadioFailure { get; }
    bool TryEnableSoftwareRadio(string adapterName, CancellationToken cancellationToken = default);
    bool TryEnableSoftwareRadio(string adapterName, Func<bool> beforeWrite, CancellationToken token) =>
        beforeWrite() && TryEnableSoftwareRadio(adapterName, token);
}
