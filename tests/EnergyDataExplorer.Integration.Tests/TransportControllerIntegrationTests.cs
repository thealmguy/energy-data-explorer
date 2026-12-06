using System.Net;
using System.Net.Http.Json;
using EnergyDataExplorer.Api.Models;
using EnergyDataExplorer.Api.Services;
using EnergyDataExplorer.Shared.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace EnergyDataExplorer.Integration.Tests;

public sealed class TransportControllerIntegrationTests
{
    private static readonly DateTimeOffset Start = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Configuration_CanBeSetAndClearedWithoutBackendDefaultsOrSecretReadback()
    {
        using var factory = Factory(configured: false);
        using var client = factory.CreateClient();
        Assert.False((await client.GetFromJsonAsync<TransportStatus>("/api/transport/status", cancellationToken: TestContext.Current.CancellationToken))!.Configured);
        var response = await client.PutAsJsonAsync("/api/transport/configuration", Credentials(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var status = await client.GetAsync("/api/transport/status", TestContext.Current.CancellationToken);
        Assert.True((await status.Content.ReadFromJsonAsync<TransportStatus>(cancellationToken: TestContext.Current.CancellationToken))!.Configured);
        Assert.DoesNotContain("password", await status.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/transport/configuration", TestContext.Current.CancellationToken)).StatusCode);
        Assert.False((await client.GetFromJsonAsync<TransportStatus>("/api/transport/status", cancellationToken: TestContext.Current.CancellationToken))!.Configured);
    }

    [Fact]
    public async Task Configuration_RejectsIncompleteCredentialsWithoutEnablingConnection()
    {
        using var factory = Factory(configured: false);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/transport/configuration", new { email = "test@example.invalid", password = "", firebaseApiKey = "test-key" }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.False((await client.GetFromJsonAsync<TransportStatus>("/api/transport/status", cancellationToken: TestContext.Current.CancellationToken))!.Configured);
    }

    [Fact]
    public async Task Summary_RejectsMissingPaymentMethod()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        var request = new
        {
            octopusApiKey = "test-key", octopusAccountNumber = "test-account",
            electricityMpan = "test-mpan", electricitySerial = "test-serial",
            from = Start, to = Start.AddDays(1), paymentMethod = (string?)null
        };
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/api/transport/summary", request, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Transport_DeniesRemoteBrowserOriginEvenOnLoopback()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", "https://remote.example");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/transport/status", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await client.PostAsJsonAsync("/api/transport/summary", Request(), cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await client.PutAsJsonAsync("/api/transport/configuration", Credentials(), cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.DeleteAsync("/api/transport/configuration", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Summary_ReturnsExplicitCoverage_AndStatusDoesNotExposeSecrets()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        var status = await client.GetAsync("/api/transport/status", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.DoesNotContain("test-password", await status.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var response = await client.PostAsJsonAsync("/api/transport/summary", Request(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        var summary = await response.Content.ReadFromJsonAsync<TransportSummary>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(summary);
        Assert.Equal(24, summary.Totals.RequestedHours);
        Assert.Equal(0, summary.Totals.ChargingHours);
        Assert.Null(summary.Totals.EvCostGbp);
    }

    [Theory]
    [InlineData("Production", "127.0.0.1")]
    [InlineData("Development", "203.0.113.1")]
    [InlineData("Development", "")]
    public async Task Transport_DeniesNonDevelopmentAndNonLoopbackRequests(string environment, string address)
    {
        using var factory = Factory(environment, address);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/transport/status", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await client.PostAsJsonAsync("/api/transport/summary", Request(), cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await client.PutAsJsonAsync("/api/transport/configuration", Credentials(), cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.DeleteAsync("/api/transport/configuration", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Theory]
    [InlineData(367)]
    [InlineData(0)]
    public async Task Summary_RejectsInvalidRanges(int days)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/transport/summary", Request() with { To = Start.AddDays(days) }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Summary_ReportsSafeUpstreamFailure()
    {
        using var factory = Factory(fail: true);
        using var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/transport/summary", Request(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("provider rejected", body);
        Assert.DoesNotContain("test-password", body);
    }

    [Fact]
    public async Task OpenApi_IncludesTransportRoutes()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/api/transport/summary", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static TransportRequest Request() => new()
    {
        OctopusApiKey = "test-key", OctopusAccountNumber = "test-account",
        ElectricityMpan = "test-mpan", ElectricitySerial = "test-serial",
        From = Start, To = Start.AddDays(1)
    };

    private static ConfigureOhmeRequest Credentials() => new()
    {
        Email = "test@example.invalid", Password = "test-password", FirebaseApiKey = "test-project"
    };

    private static WebApplicationFactory<Program> Factory(
        string environment = "Development", string address = "127.0.0.1", bool fail = false, bool configured = true) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureTestServices(services =>
            {
                services.Configure<OhmeOptions>(o =>
                {
                    o.Enabled = true; o.Email = "test@example.invalid"; o.Password = "test-password"; o.FirebaseApiKey = "test-project";
                });
                services.AddSingleton<IStartupFilter>(new PeerFilter(address));
                var ohme = new Mock<IOhmeChargingService>();
                var runtimeConfigured = configured;
                ohme.SetupGet(s => s.IsConfigured).Returns(() => runtimeConfigured);
                ohme.Setup(s => s.ConfigureAsync(It.IsAny<ConfigureOhmeRequest>(), It.IsAny<CancellationToken>()))
                    .Callback(() => runtimeConfigured = true).Returns(Task.CompletedTask);
                ohme.Setup(s => s.DisconnectAsync(It.IsAny<CancellationToken>()))
                    .Callback(() => runtimeConfigured = false).Returns(Task.CompletedTask);
                var setup = ohme.Setup(s => s.GetHistoryAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()));
                if (fail) setup.ThrowsAsync(new TransportUpstreamException("The provider rejected the request."));
                else setup.ReturnsAsync(Array.Empty<ChargingBucket>());
                services.AddSingleton(ohme.Object);
                var octopus = new Mock<IOctopusEnergyService>();
                octopus.Setup(s => s.GetPrivateConsumptionAsync(It.IsAny<string>(), It.IsAny<MeterConfiguration>(),
                    It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(Array.Empty<EnergyReading>());
                services.AddSingleton(octopus.Object);
                var pricing = new Mock<IOctopusTariffService>();
                pricing.Setup(s => s.GetPricingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new ElectricityPricing([], [], []));
                services.AddSingleton(pricing.Object);
            });
        });

    private sealed class PeerFilter(string address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = address.Length == 0 ? null : IPAddress.Parse(address);
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
