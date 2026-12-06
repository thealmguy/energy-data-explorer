using EnergyDataExplorer.Shared.Enums;
using EnergyDataExplorer.Shared.Models;
using static EnergyDataExplorer.Shared.Models.TransportCalendar;

namespace EnergyDataExplorer.Api.Services;

public sealed class TransportAnalysisService : ITransportAnalysisService
{
    public TransportSummary Analyse(DateTimeOffset from, DateTimeOffset to, TransportPeriod period,
        IReadOnlyList<EnergyReading> imports, IReadOnlyList<ChargingBucket> charging, ElectricityPricing pricing)
    {
        var hourly = new List<TransportBucket>();
        var importsByHour = new Dictionary<DateTimeOffset, List<EnergyReading>>();
        foreach (var reading in imports.Where(r => r.FuelType == FuelType.Electricity))
        {
            var utc = reading.IntervalStart.ToUniversalTime();
            var hour = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
            if (hour < from) hour = from.ToUniversalTime();
            for (; hour < reading.IntervalEnd && hour < to; hour = hour.AddHours(1))
            {
                if (!importsByHour.TryGetValue(hour, out var rows)) importsByHour[hour] = rows = [];
                rows.Add(reading);
            }
        }
        var relevantCharges = charging.ToLookup(r => r.Start.ToUniversalTime());
        for (var start = from.ToUniversalTime(); start < to; start = start.AddHours(1))
        {
            var end = start.AddHours(1);
            var readings = importsByHour.TryGetValue(start, out var indexed)
                ? indexed.OrderBy(r => r.IntervalStart).ToList() : [];
            var warnings = new List<string>();
            var complete = readings.Count == 2 && readings[0].IntervalStart == start
                && readings[0].IntervalEnd == start.AddMinutes(30)
                && readings[1].IntervalStart == start.AddMinutes(30) && readings[1].IntervalEnd == end
                && readings.All(r => r.ConsumptionKwh >= 0);
            decimal? import = complete ? readings.Sum(r => r.ConsumptionKwh) : null;
            if (!complete) warnings.Add("Import intervals are missing, overlapping or incompatible.");
            var chargeRows = relevantCharges[start].ToList();
            var charge = chargeRows.Count == 1 && chargeRows[0].End == end ? chargeRows[0] : null;
            if (charge is null) warnings.Add("Charging coverage is unknown; an omitted bucket is not assumed to be zero.");
            var validCharge = charge is { EnergyKwh: >= 0, SolarEnergyKwh: 0 };
            if (charge is not null && !validCharge)
                warnings.Add("Charging is incompatible with the no-solar/no-battery grid assumption.");
            var compatible = complete && validCharge && charge!.EnergyKwh <= import;
            if (complete && validCharge && !compatible)
                warnings.Add("Reported charging exceeds total hourly import; the split is unavailable.");
            decimal? importCost = null;
            decimal? evCost = null;
            if (complete)
            {
                var rates = readings.Select(r => CoveringRate(pricing.UnitRates, r.IntervalStart, r.IntervalEnd)).ToList();
                if (rates.All(r => r is not null))
                {
                    importCost = readings.Zip(rates).Sum(pair => pair.First.ConsumptionKwh * pair.Second!.Pence / 100m);
                    if (compatible) evCost = rates.Sum(r => charge!.EnergyKwh / 2 * r!.Pence / 100m);
                }
                else warnings.Add("Unit-rate coverage is missing, overlapping or changes within an import interval.");
            }
            hourly.Add(new TransportBucket(start, end, import, charge?.EnergyKwh,
                compatible ? import - charge!.EnergyKwh : null,
                importCost, evCost, evCost.HasValue ? importCost - evCost : null,
                1, complete ? 1 : 0, charge is null ? 0 : 1, evCost.HasValue ? 1 : 0, warnings));
        }

        var buckets = hourly.GroupBy(h => PeriodStart(h.Start, period))
            .Select(g => Aggregate(g.ToList())).ToList();
        var firstDay = LocalDate(from);
        var lastDay = LocalDate(to);
        var days = lastDay.DayNumber - firstDay.DayNumber;
        var coveredDays = 0;
        decimal standing = 0;
        for (var day = firstDay; day < lastDay; day = day.AddDays(1))
        {
            var rate = CoveringRate(pricing.StandingCharges, LocalMidnight(day), LocalMidnight(day.AddDays(1)));
            if (rate is not null && rate.Pence >= 0) { standing += rate.Pence / 100m; coveredDays++; }
        }
        var overallWarnings = pricing.Warnings.Concat(new[]
        {
            "Charging is compared with total hourly import. EV cost uses the average half-hour unit rate; import cost uses measured half-hour usage. Costs are estimates, not a bill.",
            "Uneven import and changing rates can produce negative residual non-EV cost estimates; charging timing within the hour is unknown.",
            "Ohme account-wide totals are treated as home charging from a single charger; device IDs are not used to filter history.",
            "Charger energy is assumed to be grid-side home charging without solar or a home battery. Measurement semantics are not independently verified.",
            "Null values are unavailable. Totals include only their covered subsets; estimated splits require complete compatible data."
        }).ToList();
        if (coveredDays != days) overallWarnings.Add("Standing charges are incomplete; the total covers only the stated days.");
        return new TransportSummary(buckets, Aggregate(hourly), coveredDays == 0 ? null : standing,
            coveredDays, days, overallWarnings);
    }

    private static ElectricityRate? CoveringRate(
        IReadOnlyList<ElectricityRate> rates, DateTimeOffset from, DateTimeOffset to)
    {
        var intersecting = rates.Where(r => r.Start < to && (r.End is null || r.End > from)).ToList();
        return intersecting.Count == 1 && intersecting[0].Start <= from
            && (intersecting[0].End is null || intersecting[0].End >= to) ? intersecting[0] : null;
    }

    private static DateTimeOffset PeriodStart(DateTimeOffset time, TransportPeriod period)
    {
        if (period == TransportPeriod.Hour) return time;
        var date = LocalDate(time);
        date = period switch
        {
            TransportPeriod.Day => date,
            TransportPeriod.Week => date.AddDays(-(((int)date.DayOfWeek + 6) % 7)),
            TransportPeriod.Month => new DateOnly(date.Year, date.Month, 1),
            TransportPeriod.Year => new DateOnly(date.Year, 1, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(period))
        };
        return LocalMidnight(date);
    }

    private static TransportBucket Aggregate(IReadOnlyList<TransportBucket> items)
    {
        var validSplit = items.Where(i => i.EvCostGbp.HasValue).ToList();
        return new TransportBucket(items[0].Start, items[^1].End,
            SumKnown(items, i => i.ImportKwh), SumKnown(items, i => i.ChargingKwh),
            SumKnown(items, i => i.NonEvKwh), SumKnown(items, i => i.ImportCostGbp),
            SumKnown(validSplit, i => i.EvCostGbp), SumKnown(validSplit, i => i.NonEvCostGbp),
            items.Sum(i => i.RequestedHours), items.Sum(i => i.ImportHours),
            items.Sum(i => i.ChargingHours), items.Sum(i => i.SplitHours),
            items.SelectMany(i => i.Warnings).Distinct().ToList());
    }

    private static decimal? SumKnown(IEnumerable<TransportBucket> items, Func<TransportBucket, decimal?> value)
    {
        var values = items.Select(value).Where(v => v.HasValue).ToList();
        return values.Count == 0 ? null : values.Sum(v => v!.Value);
    }
}
