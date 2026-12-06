using EnergyDataExplorer.Shared.Models;

namespace EnergyDataExplorer.Api.Services;

public interface ITransportAnalysisService
{
    TransportSummary Analyse(DateTimeOffset from, DateTimeOffset to, TransportPeriod period,
        IReadOnlyList<EnergyReading> imports, IReadOnlyList<ChargingBucket> charging, ElectricityPricing pricing);
}
