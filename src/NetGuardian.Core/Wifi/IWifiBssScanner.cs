using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public interface IWifiBssScanner
{
    Task<IReadOnlyList<WifiBssEntry>> ScanBssListAsync(bool triggerFreshScan = true, CancellationToken cancellationToken = default);
}
