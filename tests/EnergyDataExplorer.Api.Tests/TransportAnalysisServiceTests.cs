using EnergyDataExplorer.Api.Services;
using EnergyDataExplorer.Shared.Enums;
using EnergyDataExplorer.Shared.Models;

namespace EnergyDataExplorer.Api.Tests;

public sealed class TransportAnalysisServiceTests
{
    private static readonly DateTimeOffset Start = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TransportAnalysisService Service = new();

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
