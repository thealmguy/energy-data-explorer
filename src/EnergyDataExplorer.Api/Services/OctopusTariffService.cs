using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnergyDataExplorer.Shared.Models;

namespace EnergyDataExplorer.Api.Services;

public sealed partial class OctopusTariffService(IHttpClientFactory clientFactory) : IOctopusTariffService
{
    private const string BaseUrl = "https://api.octopus.energy/v1";

    public async Task<ElectricityPricing> GetPricingAsync(
        string apiKey, string accountNumber, string mpan, string paymentMethod,
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        try
        {
            using var account = await GetJsonAsync(
                $"{BaseUrl}/accounts/{Uri.EscapeDataString(accountNumber)}/", apiKey, cancellationToken);
            var meters = account.RootElement.GetProperty("properties").EnumerateArray()
                .SelectMany(p => p.GetProperty("electricity_meter_points").EnumerateArray())
                .Where(m => m.GetProperty("mpan").GetString() == mpan
                    && !m.GetProperty("is_export").GetBoolean()).ToList();
            if (meters.Count != 1)
                throw new TransportUpstreamException("The selected import MPAN is not unique in the Octopus account.");

            var agreements = meters[0].GetProperty("agreements").EnumerateArray()
                .Select(a => new Agreement(a.GetProperty("tariff_code").GetString()!,
                    a.GetProperty("valid_from").GetDateTimeOffset(), OptionalEnd(a.GetProperty("valid_to"))))
                .Where(a => a.Start < to && (a.End is null || a.End > from))
                .OrderBy(a => a.Start).ToList();
            if (agreements.Count == 0)
                throw new TransportUpstreamException("No electricity agreement covers the requested period.");
            if (agreements.Zip(agreements.Skip(1)).Any(p => p.First.End is null || p.First.End > p.Second.Start))
                throw new TransportUpstreamException("Octopus returned overlapping tariff agreements.");

            var units = new List<ElectricityRate>();
            var standing = new List<ElectricityRate>();
            var warnings = new List<string>();
            foreach (var agreement in agreements)
            {
                var match = SingleRegisterTariff().Match(agreement.Code);
                if (!match.Success)
                {
                    warnings.Add("A tariff is not a supported single-register import tariff; its costs are unavailable.");
                    continue;
                }
                if (agreement.Code.Contains("INTELLI", StringComparison.OrdinalIgnoreCase))
                    warnings.Add("Intelligent tariff: these standard-rate estimates exclude discounted dispatch overrides.");
                var start = agreement.Start > from ? agreement.Start : from;
                var end = agreement.End is { } validTo && validTo < to ? validTo : to;
                var product = match.Groups[1].Value;
                using var productJson = await GetJsonAsync(
                    $"{BaseUrl}/products/{Uri.EscapeDataString(product)}/?tariffs_active_at={Uri.EscapeDataString(start.ToString("o"))}",
                    apiKey, cancellationToken);
                var region = "_" + match.Groups[2].Value;
                var tariffs = productJson.RootElement.GetProperty("single_register_electricity_tariffs").GetProperty(region);
                var candidates = tariffs.EnumerateObject().Where(p =>
                    p.Value.TryGetProperty("code", out var code) && code.GetString() == agreement.Code);
                var tariff = candidates.FirstOrDefault(p => paymentMethod == "DIRECT_DEBIT"
                    ? p.Name == "direct_debit_monthly" : p.Name == "varying");
                if (tariff.Value.ValueKind == JsonValueKind.Undefined)
                    throw new TransportUpstreamException("The selected payment method has no matching product tariff.");
                var links = tariff.Value.GetProperty("links").EnumerateArray();
                var unitUrl = links.Single(l => l.GetProperty("rel").GetString() == "standard_unit_rates")
                    .GetProperty("href").GetString()!;
                var standingUrl = links.Single(l => l.GetProperty("rel").GetString() == "standing_charges")
                    .GetProperty("href").GetString()!;
                units.AddRange(await ReadRatesAsync(unitUrl, apiKey, paymentMethod, start, end, cancellationToken));
                standing.AddRange(await ReadRatesAsync(standingUrl, apiKey, paymentMethod, start, end, cancellationToken));
            }
            return new ElectricityPricing(units, standing, warnings.Distinct().ToList());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new TransportUpstreamException("Octopus returned incompatible account or tariff data.");
        }
    }

    private async Task<IReadOnlyList<ElectricityRate>> ReadRatesAsync(
        string url, string apiKey, string paymentMethod, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var next = url + (url.Contains('?') ? "&" : "?") +
            $"period_from={Uri.EscapeDataString(from.ToString("o"))}&period_to={Uri.EscapeDataString(to.ToString("o"))}&page_size=1500";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rates = new List<ElectricityRate>();
        while (next is not null)
        {
            if (!seen.Add(next) || seen.Count > 100)
                throw new TransportUpstreamException("Octopus returned an invalid or excessive pagination sequence.");
            using var page = await GetJsonAsync(next, apiKey, ct);
            foreach (var row in page.RootElement.GetProperty("results").EnumerateArray())
            {
                var method = row.GetProperty("payment_method").GetString();
                if (method is not null && method != paymentMethod) continue;
                var start = row.GetProperty("valid_from").GetDateTimeOffset();
                var end = OptionalEnd(row.GetProperty("valid_to")) ?? to;
                if (end <= start) throw new FormatException();
                start = start < from ? from : start;
                end = end > to ? to : end;
                if (start < end)
                    rates.Add(new ElectricityRate(start, end, row.GetProperty("value_inc_vat").GetDecimal()));
            }
            next = page.RootElement.GetProperty("next").GetString();
        }
        return rates;
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string apiKey, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.Port != 443 || uri.UserInfo.Length != 0
            || (uri.Host != "api.octopus.energy" && uri.Host != "api.oegb-kraken.energy"))
            throw new TransportUpstreamException("Octopus returned an untrusted data link.");
        using var request = OhmeChargingService.PrivateRequest(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:")));
        using var response = await clientFactory.CreateClient("octopus-tariffs").SendAsync(request, ct);
        return await TransportUpstreamException.ReadJsonAsync(response, ct);
    }

    private static DateTimeOffset? OptionalEnd(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : value.GetDateTimeOffset();

    [GeneratedRegex(@"^E-1R-(.+)-([A-P])$", RegexOptions.CultureInvariant)]
    private static partial Regex SingleRegisterTariff();

    private sealed record Agreement(string Code, DateTimeOffset Start, DateTimeOffset? End);
}
