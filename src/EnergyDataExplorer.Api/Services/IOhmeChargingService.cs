using EnergyDataExplorer.Shared.Models;

namespace EnergyDataExplorer.Api.Services;

public interface IOhmeChargingService
{
    bool IsConfigured { get; }
    Task ConfigureAsync(ConfigureOhmeRequest request, CancellationToken cancellationToken);
    Task DisconnectAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<ChargingBucket>> GetHistoryAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}
