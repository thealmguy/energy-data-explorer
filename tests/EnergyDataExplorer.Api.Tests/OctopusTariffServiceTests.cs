using System.Net;
using System.Text;
using System.Text.Json;
using EnergyDataExplorer.Api.Services;

namespace EnergyDataExplorer.Api.Tests;

public sealed class OctopusTariffServiceTests
{
    private static readonly DateTimeOffset Start = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Pricing_UsesImportAgreementAndTrustedLinks_PagesAndFiltersPaymentMethod()
    {
        var paths = new List<string>();
        using var handler = new CallbackHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            Assert.True(request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("EnergyDataExplorer.PrivateRequest"), out var privacy) && privacy);
            object body;
            if (path.Contains("/accounts/")) body = Account("E-1R-TEST-A");
            else if (path == "/v1/products/TEST/") body = Product("https://api.octopus.energy/v1/unit/");
            else if (path == "/v1/unit/") body = new
            {
                next = "https://api.octopus.energy/v1/next/", results = new[] {
                    Rate(5m, "DIRECT_DEBIT"), Rate(99m, "NON_DIRECT_DEBIT") }
            };
            else if (path == "/v1/next/") body = new { next = (string?)null, results = new[] { Rate(-2m, null) } };
            else body = new { next = (string?)null, results = new[] { Rate(50m, null) } };
            return Task.FromResult(Json(body));
        });
        using var client = new HttpClient(handler);
        var sut = new OctopusTariffService(new ClientFactory(client));
        var result = await sut.GetPricingAsync("test-key", "account", "import-mpan", "DIRECT_DEBIT",
            Start, Start.AddDays(1), CancellationToken.None);
        Assert.Equal(new[] { 5m, -2m }, result.UnitRates.Select(r => r.Pence));
        Assert.Equal(50m, Assert.Single(result.StandingCharges).Pence);
        Assert.Contains("/v1/next/", paths);
    }

    [Fact]
    public async Task Pricing_RejectsUntrustedProviderLinksBeforeSendingCredentials()
    {
        var calls = 0;
        using var handler = new CallbackHandler((request, _) =>
        {
            calls++;
            return Task.FromResult(Json(request.RequestUri!.AbsolutePath.Contains("/accounts/")
                ? Account("E-1R-TEST-A") : Product("https://untrusted.example/unit/")));
        });
        using var client = new HttpClient(handler);
        var sut = new OctopusTariffService(new ClientFactory(client));
        await Assert.ThrowsAsync<TransportUpstreamException>(() => sut.GetPricingAsync(
            "test-key", "account", "import-mpan", "DIRECT_DEBIT", Start, Start.AddDays(1), CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Pricing_UnsupportedRegistersRemainEnergyOnly()
    {
        using var handler = new CallbackHandler((_, _) => Task.FromResult(Json(Account("E-2R-TEST-A"))));
        using var client = new HttpClient(handler);
        var result = await new OctopusTariffService(new ClientFactory(client)).GetPricingAsync(
            "key", "account", "import-mpan", "DIRECT_DEBIT", Start, Start.AddDays(1), CancellationToken.None);
        Assert.Empty(result.UnitRates);
        Assert.NotEmpty(result.Warnings);
    }

    private static object Account(string tariff) => new
    {
        properties = new[] { new { electricity_meter_points = new[] {
            new { mpan = "import-mpan", is_export = true, agreements = Array.Empty<object>() },
            new { mpan = "import-mpan", is_export = false, agreements = new object[] { new
                { tariff_code = tariff, valid_from = Start, valid_to = (DateTimeOffset?)null } } } } } }
    };

    private static object Product(string unitLink) => new
    {
        single_register_electricity_tariffs = new Dictionary<string, object>
        {
            ["_A"] = new { direct_debit_monthly = new { code = "E-1R-TEST-A", links = new[] {
                new { rel = "standard_unit_rates", href = unitLink },
                new { rel = "standing_charges", href = "https://api.octopus.energy/v1/standing/" } } } }
        }
    };

    private static object Rate(decimal pence, string? payment) => new
    {
        value_inc_vat = pence, valid_from = Start, valid_to = Start.AddDays(1), payment_method = payment
    };
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
