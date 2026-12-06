using EnergyDataExplorer.Shared.Models;

namespace EnergyDataExplorer.Api.Services;

public interface IOctopusTariffService
{
    Task<ElectricityPricing> GetPricingAsync(
        string apiKey, string accountNumber, string mpan, string paymentMethod,
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}
