using EnergyDataExplorer.Api.Services;
using EnergyDataExplorer.Shared.Enums;
using EnergyDataExplorer.Shared.Models;

namespace EnergyDataExplorer.Api.Tests;

public sealed class TransportAnalysisServiceTests
{
    private static readonly DateTimeOffset Start = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TransportAnalysisService Service = new();

    [Theory]
    [InlineData(4278, 3042, 1236, false)]
    [InlineData(4278, 3042, 1236, true)]
    [InlineData(8307, 7021, 1286, false)]
    [InlineData(4445, 3373, 1072, false)]
    [InlineData(4000, 4000, 0, false)]
    public void UnevenHalfHours_UseHourlyTotalsAndAverageRates(
        int importWh, int chargingWh, int nonEvWh, bool reverse)
    {
        var import = importWh / 1000m;
        var charge = chargingWh / 1000m;
        var first = reverse ? import - 0.5m : 0.5m;
        var second = import - first;
        var pricing = new ElectricityPricing([
            new(Start, Start.AddMinutes(30), 7),
            new(Start.AddMinutes(30), Start.AddHours(1), 25)], [], []);

        var result = Service.Analyse(Start, Start.AddHours(1), TransportPeriod.Hour,
            Imports(Start, first, second),
            [new(Start, Start.AddHours(1), charge, 0, "device")], pricing);

        var bucket = Assert.Single(result.Buckets);
        Assert.Equal(import, bucket.ImportKwh);
        Assert.Equal(charge, bucket.ChargingKwh);
        Assert.Equal(nonEvWh / 1000m, bucket.NonEvKwh);
        Assert.Equal(bucket.ImportKwh, bucket.ChargingKwh + bucket.NonEvKwh);
        Assert.Equal((first * 7 + second * 25) / 100m, bucket.ImportCostGbp);
        Assert.Equal(charge * 16 / 100m, bucket.EvCostGbp);
        Assert.Equal(bucket.ImportCostGbp - bucket.EvCostGbp, bucket.NonEvCostGbp);
        Assert.Equal(1, bucket.ImportHours);
        Assert.Equal(1, bucket.ChargingHours);
        Assert.Equal(1, bucket.SplitHours);
        Assert.Empty(bucket.Warnings);
    }

    [Fact]
    public void DailyRollup_IncludesHourlyCompatibleSplitsButExcludesHourlyExcess()
    {
        var imports = Enumerable.Range(0, 3)
            .SelectMany(hour => Imports(Start.AddHours(hour), 1m, 3m)).ToArray();
        var charging = new[]
        {
            new ChargingBucket(Start, Start.AddHours(1), 3m, 0, "device"),
            new ChargingBucket(Start.AddHours(1), Start.AddHours(2), 5m, 0, "device"),
            new ChargingBucket(Start.AddHours(2), Start.AddHours(3), 1m, 0, "device")
        };
        var result = Service.Analyse(Start, Start.AddDays(1), TransportPeriod.Day,
            imports, charging, new ElectricityPricing([new(Start, Start.AddDays(1), 10)], [], []));

        var bucket = Assert.Single(result.Buckets);
        Assert.Equal(12m, bucket.ImportKwh);
        Assert.Equal(9m, bucket.ChargingKwh);
        Assert.Equal(4m, bucket.NonEvKwh);
        Assert.Equal(1.2m, bucket.ImportCostGbp);
        Assert.Equal(0.4m, bucket.EvCostGbp);
        Assert.Equal(0.4m, bucket.NonEvCostGbp);
        Assert.Equal(2, bucket.SplitHours);
        Assert.Equal(24, bucket.RequestedHours);
        Assert.Equal(4m, result.Totals.NonEvKwh);
        Assert.Equal(0.4m, result.Totals.EvCostGbp);
        Assert.Equal(2, result.Totals.SplitHours);
    }

    [Theory]
    [InlineData(7, 25)]
    [InlineData(-7, 25)]
    public void MixedRates_ConserveEnergyAndCost_WithoutRoundingAllocation(int firstRate, int secondRate)
    {
        var imports = Imports(Start, 2m, 2.5m);
        var charges = new[] { new ChargingBucket(Start, Start.AddHours(1), 3.5m, 0, "device") };
        var pricing = new ElectricityPricing([
            new(Start, Start.AddMinutes(30), firstRate),
            new(Start.AddMinutes(30), Start.AddHours(1), secondRate)], [], []);
        var result = Service.Analyse(Start, Start.AddDays(1), TransportPeriod.Day, imports, charges, pricing);
        var totals = result.Totals;
        Assert.Equal(4.5m, totals.ImportKwh);
        Assert.Equal(1m, totals.NonEvKwh);
        Assert.Equal(1.75m * (firstRate + secondRate) / 100m, totals.EvCostGbp);
        Assert.Equal(totals.ImportCostGbp, totals.EvCostGbp + totals.NonEvCostGbp);
        Assert.Equal(1, totals.SplitHours);
        Assert.Equal(24, totals.RequestedHours);
    }

    [Theory]
    [InlineData("excess")]
    [InlineData("solar")]
    [InlineData("missing-import")]
    [InlineData("missing-price")]
    [InlineData("duplicate-price")]
    public void InvalidSources_WithholdSplitInsteadOfClamping(string scenario)
    {
        var imports = scenario == "missing-import" ? Imports(Start, 2m, 2m).Take(1).ToArray() : Imports(Start, 2m, 2m);
        var charges = new[] { new ChargingBucket(Start, Start.AddHours(1),
            scenario == "excess" ? 5m : 3m, scenario == "solar" ? 1m : 0m, "device") };
        var rate = new ElectricityRate(Start, Start.AddDays(1), 10);
        var rates = scenario switch
        {
            "missing-price" => Array.Empty<ElectricityRate>(),
            "duplicate-price" => new[] { rate, rate },
            _ => new[] { rate }
        };
        var result = Service.Analyse(Start, Start.AddDays(1), TransportPeriod.Hour, imports, charges,
            new ElectricityPricing(rates, [], []));
        Assert.Null(result.Totals.EvCostGbp);
        Assert.Null(result.Totals.NonEvCostGbp);
        Assert.Equal(0, result.Totals.SplitHours);
        Assert.NotEmpty(result.Buckets[0].Warnings);
        if (scenario == "excess")
        {
            Assert.Equal(4m, result.Totals.ImportKwh);
            Assert.Equal(5m, result.Totals.ChargingKwh);
            Assert.Null(result.Totals.NonEvKwh);
            Assert.Contains("Reported charging exceeds total hourly import; the split is unavailable.",
                result.Buckets[0].Warnings);
        }
    }

    [Fact]
    public void OmittedCharging_IsUnknown_WhereExplicitZeroIsValid()
    {
        var imports = Imports(Start, 0.2m, 0.3m);
        var prices = new ElectricityPricing([new(Start, Start.AddDays(1), 10)], [], []);
        var missing = Service.Analyse(Start, Start.AddDays(1), TransportPeriod.Day, imports, [], prices);
        var zero = Service.Analyse(Start, Start.AddDays(1), TransportPeriod.Day, imports,
            [new(Start, Start.AddHours(1), 0, 0, "device")], prices);
        Assert.Null(missing.Totals.ChargingKwh);
        Assert.Null(missing.Totals.EvCostGbp);
        Assert.Equal(0m, zero.Totals.EvCostGbp);
        Assert.Equal(0.5m, zero.Totals.NonEvKwh);
    }

    [Theory]
    [InlineData(2024, 3, 31, 23)]
    [InlineData(2024, 10, 27, 25)]
    public void UkDstDays_CountRealHoursAndOneStandingCharge(int year, int month, int day, int hours)
    {
        var date = new DateOnly(year, month, day);
        var from = TransportCalendar.LocalMidnight(date);
        var to = TransportCalendar.LocalMidnight(date.AddDays(1));
        var pricing = new ElectricityPricing([], [new(from, to, 50)], []);
        var result = Service.Analyse(from, to, TransportPeriod.Day, [], [], pricing);
        Assert.Equal(hours, result.Totals.RequestedHours);
        Assert.Single(result.Buckets);
        Assert.Equal(0.5m, result.StandingChargeGbp);
        Assert.Equal(1, result.StandingChargeDays);
    }

    private static EnergyReading[] Imports(DateTimeOffset start, decimal first, decimal second) =>
        [new(start, start.AddMinutes(30), first, FuelType.Electricity),
         new(start.AddMinutes(30), start.AddHours(1), second, FuelType.Electricity)];
}
