using System.Text.Json.Serialization;

namespace EnergyDataExplorer.Shared.Models;

[JsonConverter(typeof(JsonStringEnumConverter<TransportPeriod>))]
public enum TransportPeriod { Hour, Day, Week, Month, Year }

/// <summary>Reported hourly charging energy; the measurement point is not independently verified.</summary>
public sealed record ChargingBucket(
    DateTimeOffset Start, DateTimeOffset End, decimal EnergyKwh,
    decimal SolarEnergyKwh, string? DeviceId);

/// <summary>A historical VAT-inclusive electricity rate in pence.</summary>
public sealed record ElectricityRate(
    DateTimeOffset Start, DateTimeOffset? End, decimal Pence);

/// <summary>Historical pricing and any limitations on its applicability.</summary>
public sealed record ElectricityPricing(
    IReadOnlyList<ElectricityRate> UnitRates,
    IReadOnlyList<ElectricityRate> StandingCharges,
    IReadOnlyList<string> Warnings);

/// <summary>Energy and estimated costs for a reporting period; null denotes unavailable data.</summary>
public sealed record TransportBucket(
    DateTimeOffset Start, DateTimeOffset End,
    decimal? ImportKwh, decimal? ChargingKwh, decimal? NonEvKwh,
    decimal? ImportCostGbp, decimal? EvCostGbp, decimal? NonEvCostGbp,
    int RequestedHours, int ImportHours, int ChargingHours, int SplitHours,
    IReadOnlyList<string> Warnings);

/// <summary>A local-only transport report with explicit coverage and estimation limitations.</summary>
public sealed record TransportSummary(
    IReadOnlyList<TransportBucket> Buckets, TransportBucket Totals,
    decimal? StandingChargeGbp, int StandingChargeDays, int RequestedDays,
    IReadOnlyList<string> Warnings);

/// <summary>Non-sensitive availability of the optional local charging integration.</summary>
public sealed record TransportStatus(bool Configured);
