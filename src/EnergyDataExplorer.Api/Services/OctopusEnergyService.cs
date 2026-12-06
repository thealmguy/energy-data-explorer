using System.Net.Http.Headers;
using System.Text.Json;
using EnergyDataExplorer.Api.Services;
using EnergyDataExplorer.Shared.Enums;
using EnergyDataExplorer.Shared.Models;

namespace EnergyDataExplorer.Api.Services;

public sealed class OctopusEnergyService(IHttpClientFactory httpClientFactory) : IOctopusEnergyService
{
    private const string ClientName = "octopus";
    private const string BaseUrl = "https://api.octopus.energy/v1";

    public async Task<IReadOnlyList<EnergyReading>> GetConsumptionAsync(
        string apiKey,
        MeterConfiguration meter,
        FuelType fuelType,
        DateTimeOffset from,
        DateTimeOffset to,
        string? groupBy = null,
        CancellationToken cancellationToken = default)
        => await FetchAsync(ClientName, apiKey, meter, fuelType, from, to, groupBy, cancellationToken);

    public Task<IReadOnlyList<EnergyReading>> GetPrivateConsumptionAsync(
        string apiKey, MeterConfiguration meter, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        => FetchAsync("transport-import", apiKey, meter, FuelType.Electricity, from, to, null, cancellationToken);

    private async Task<IReadOnlyList<EnergyReading>> FetchAsync(
        string clientName, string apiKey, MeterConfiguration meter, FuelType fuelType,
        DateTimeOffset from, DateTimeOffset to, string? groupBy, CancellationToken cancellationToken)
    {
        var segment = fuelType == FuelType.Electricity
            ? $"electricity-meter-points/{meter.MeterPointReference}/meters/{meter.SerialNumber}/consumption"
            : $"gas-meter-points/{meter.MeterPointReference}/meters/{meter.SerialNumber}/consumption";

        var readings = new List<EnergyReading>();
        var nextUrl = BuildUrl(segment, from, to, groupBy);
        var visited = new HashSet<string>();

        var client = httpClientFactory.CreateClient(clientName);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{apiKey}:")));

        while (nextUrl is not null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, nextUrl);
            if (clientName == "transport-import")
            {
                if (!visited.Add(nextUrl) || visited.Count > 100)
                    throw new TransportUpstreamException("Octopus returned an invalid consumption pagination sequence.");
                if (!Uri.TryCreate(nextUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                    || uri.Host != "api.octopus.energy" || uri.Port != 443 || uri.UserInfo.Length != 0)
                    throw new TransportUpstreamException("Octopus returned an untrusted consumption link.");
                request.Options.Set(new HttpRequestOptionsKey<bool>("EnergyDataExplorer.PrivateRequest"), true);
            }
            using var response = await client.SendAsync(request, cancellationToken);
            if (clientName == "transport-import") TransportUpstreamException.CheckResponse(response);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (clientName == "transport-import")
            {
                using var document = JsonDocument.Parse(json);
                try
                {
                    foreach (var row in document.RootElement.GetProperty("results").EnumerateArray())
                    {
                        _ = row.GetProperty("consumption").GetDecimal();
                        _ = row.GetProperty("interval_start").GetDateTimeOffset();
                        _ = row.GetProperty("interval_end").GetDateTimeOffset();
                    }
                    _ = document.RootElement.GetProperty("next").GetString();
                }
                catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    throw new TransportUpstreamException("Octopus returned incompatible consumption fields.");
                }
            }
            var page = JsonSerializer.Deserialize<OctopusConsumptionPage>(json, JsonOptions);
            if (clientName == "transport-import" && page?.Results is null)
                throw new TransportUpstreamException("Octopus returned incompatible consumption data.");

            if (page?.Results is not null)
            {
                readings.AddRange(page.Results.Select(r => new EnergyReading(
                    r.IntervalStart,
                    r.IntervalEnd,
                    r.Consumption,
                    fuelType)));
            }

            nextUrl = page?.Next;
        }

        return readings;
    }

    private static string BuildUrl(string segment, DateTimeOffset from, DateTimeOffset to, string? groupBy) =>
        $"{BaseUrl}/{segment}/?period_from={Uri.EscapeDataString(from.ToString("o"))}" +
        $"&period_to={Uri.EscapeDataString(to.ToString("o"))}&page_size=1500&order_by=period" +
        (groupBy is not null ? $"&group_by={groupBy}" : string.Empty);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private sealed record OctopusConsumptionPage(
        int Count,
        string? Next,
        string? Previous,
        IReadOnlyList<OctopusConsumptionResult>? Results);

    private sealed record OctopusConsumptionResult(
        decimal Consumption,
        DateTimeOffset IntervalStart,
        DateTimeOffset IntervalEnd);
}
