using System.Net;
using System.Text;
using System.Text.Json;
using EnergyDataExplorer.Api.Services;
using EnergyDataExplorer.Shared.Models;
using Microsoft.Extensions.Options;

namespace EnergyDataExplorer.Api.Tests;

public sealed class OhmeChargingServiceTests
{
    private static readonly DateTimeOffset Start = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Configure_ReplacesCredentialsAndClearsOldTokenAndCachedHistory()
    {
        var logins = new List<string>();
        var historyCalls = 0;
        using var handler = new CallbackHandler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                logins.Add(await request.Content!.ReadAsStringAsync(ct));
                return Json(new { idToken = Token(logins.Count == 1 ? "user-1" : "user-2"), refreshToken = "refresh" });
            }
            historyCalls++;
            Assert.EndsWith(logins.Count == 1 ? "/users/user-1" : "/users/user-2", request.RequestUri!.AbsolutePath);
            return Json(History());
        });
        using var client = new HttpClient(handler);
        using var sut = Service(client, new TestClock(Start));
        await sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None);
        await sut.ConfigureAsync(new ConfigureOhmeRequest
        {
            Email = "other@example.invalid", Password = "replacement-password", FirebaseApiKey = "replacement-key"
        }, CancellationToken.None);
        await sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None);
        Assert.Equal(2, historyCalls);
        Assert.Equal(2, logins.Count);
        Assert.Contains("email=other%40example.invalid", logins[1]);
        Assert.Contains("password=replacement-password", logins[1]);
        Assert.DoesNotContain("refreshToken", logins[1]);
    }

    [Fact]
    public async Task Disconnect_ClearsConfigurationAndPreventsCachedHistoryAccess()
    {
        using var handler = new CallbackHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post
            ? Json(new { idToken = Token("user-1"), refreshToken = "refresh" }) : Json(History())));
        using var client = new HttpClient(handler);
        using var sut = Service(client, new TestClock(Start));
        await sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None);
        await sut.DisconnectAsync(CancellationToken.None);
        Assert.False(sut.IsConfigured);
        var exception = await Assert.ThrowsAsync<TransportUpstreamException>(() =>
            sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None));
        Assert.Equal(503, exception.StatusCode);
    }

    [Fact]
    public async Task History_SurfacesThrottlingAndRetryAfter_WithoutRetrying()
    {
        var calls = 0;
        using var handler = new CallbackHandler((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        using var sut = Service(client, new TestClock(Start));
        var ex = await Assert.ThrowsAsync<TransportUpstreamException>(() =>
            sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None));
        Assert.Equal(503, ex.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(3), ex.RetryAfter);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task History_UsesFirebaseAuthAndCoalescesConcurrentRequests()
    {
        var requests = new List<(string Path, string Body)>();
        var token = Token("user-1");
        using var handler = new CallbackHandler(async (request, ct) =>
        {
            requests.Add((request.RequestUri!.AbsolutePath,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            Assert.True(request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("EnergyDataExplorer.PrivateRequest"), out var isPrivate) && isPrivate);
            if (request.Method == HttpMethod.Post)
                return Json(new { idToken = token, refreshToken = "refresh-value" });
            Assert.Equal("Firebase", request.Headers.Authorization?.Scheme);
            Assert.Equal(token, request.Headers.Authorization?.Parameter);
            Assert.Contains($"startTs={Start.ToUnixTimeMilliseconds()}", request.RequestUri.Query);
            Assert.Contains($"endTs={Start.AddHours(1).ToUnixTimeMilliseconds()}", request.RequestUri.Query);
            Assert.Contains("granularity=HOUR", request.RequestUri.Query);
            Assert.EndsWith("/users/user-1", request.RequestUri.AbsolutePath);
            return Json(History());
        });
        using var client = new HttpClient(handler);
        using var sut = Service(client, new TestClock(Start));

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None)));

        Assert.Equal(2, requests.Count);
        Assert.Contains("email=test%40example.invalid", requests[0].Body);
        Assert.Contains("password=test-password", requests[0].Body);
        Assert.Contains("returnSecureToken=true", requests[0].Body);
        Assert.All(results, r => Assert.Equal(3.5m, Assert.Single(r).EnergyKwh));
    }

    [Fact]
    public async Task History_RefreshesAfter45Minutes_WithoutAnotherPasswordLogin()
    {
        var bodies = new List<string>();
        using var handler = new CallbackHandler(async (request, ct) =>
        {
            if (request.Method != HttpMethod.Post) return Json(History());
            bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return request.RequestUri!.Host == "securetoken.googleapis.com"
                ? Json(new { id_token = Token("user-1"), refresh_token = "new-refresh" })
                : Json(new { idToken = Token("user-1"), refreshToken = "original-refresh" });
        });
        using var client = new HttpClient(handler);
        var clock = new TestClock(Start);
        using var sut = Service(client, clock);
        await sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None);
        clock.Now = Start.AddMinutes(46);
        await sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None);
        Assert.Equal(2, bodies.Count);
        Assert.Contains("grantType=refresh_token", bodies[1]);
        Assert.Contains("refreshToken=original-refresh", bodies[1]);
        Assert.DoesNotContain("password", bodies[1]);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "device-1")]
    [InlineData("device-3", null)]
    [InlineData("device-3", "device-1")]
    public async Task History_UsesAccountWideTotals_RegardlessOfDeviceIds(string? returnedDeviceId, string? configuredDeviceId)
    {
        var history = new
        {
            granularity = "HOUR",
            stats = new[]
            {
                new { deviceId = returnedDeviceId, startTime = Start.ToUnixTimeMilliseconds(),
                    endTime = Start.AddHours(1).ToUnixTimeMilliseconds(), energyChargedTotalWh = 3500, solarEnergyChargedWh = 0 },
                new { deviceId = (string?)"device-2", startTime = Start.AddHours(1).ToUnixTimeMilliseconds(),
                    endTime = Start.AddHours(2).ToUnixTimeMilliseconds(), energyChargedTotalWh = 1500, solarEnergyChargedWh = 0 }
            }
        };
        using var handler = new CallbackHandler((request, _) => Task.FromResult(
            request.Method == HttpMethod.Post ? Json(new { idToken = Token("user-1"), refreshToken = "refresh" }) : Json(history)));
        using var client = new HttpClient(handler);
        using var sut = Service(client, new TestClock(Start), configuredDeviceId);

        var result = await sut.GetHistoryAsync(Start, Start.AddHours(2), CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.Equal(5m, result.Sum(row => row.EnergyKwh));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("devices")]
    [InlineData("seconds")]
    [InlineData("unidentified-overlap")]
    public async Task History_RejectsIncompatibleOrOverlappingData(string scenario)
    {
        var row = new
        {
            deviceId = scenario == "unidentified-overlap" ? null : "device-1",
            startTime = scenario == "seconds" ? Start.ToUnixTimeSeconds() : Start.ToUnixTimeMilliseconds(),
            endTime = Start.AddHours(1).ToUnixTimeMilliseconds(),
            energyChargedTotalWh = 3500, solarEnergyChargedWh = 0
        };
        object history = scenario switch
        {
            "duplicate" or "unidentified-overlap" => new { granularity = "HOUR", stats = new[] { row, row } },
            "devices" => new { granularity = "HOUR", stats = new object[] { row, new
                { deviceId = "device-2", row.startTime, row.endTime, row.energyChargedTotalWh, row.solarEnergyChargedWh } } },
            _ => new { granularity = "HOUR", stats = new[] { row } }
        };
        using var handler = new CallbackHandler((request, _) => Task.FromResult(
            request.Method == HttpMethod.Post ? Json(new { idToken = Token("user-1"), refreshToken = "refresh" }) : Json(history)));
        using var client = new HttpClient(handler);
        using var sut = Service(client, new TestClock(Start));
        await Assert.ThrowsAsync<TransportUpstreamException>(() => sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None));
    }

    [Fact]
    public async Task History_DoesNotLeakRejectedAuthenticationResponse()
    {
        using var handler = new CallbackHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            { Content = new StringContent("private-response-with-token") }));
        using var client = new HttpClient(handler);
        using var sut = Service(client, new TestClock(Start));
        var ex = await Assert.ThrowsAsync<TransportUpstreamException>(() => sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None));
        Assert.DoesNotContain("private-response", ex.Message);
        Assert.Equal(502, ex.StatusCode);
    }

    [Fact]
    public async Task History_RejectsTokenWithoutUserId()
    {
        using var handler = new CallbackHandler((_, _) => Task.FromResult(Json(new
            { idToken = "header.e30.signature", refreshToken = "refresh" })));
        using var client = new HttpClient(handler);
        using var sut = Service(client, new TestClock(Start));
        await Assert.ThrowsAsync<TransportUpstreamException>(() => sut.GetHistoryAsync(Start, Start.AddHours(1), CancellationToken.None));
    }

    private static object History() => new
    {
        granularity = "HOUR",
        stats = new[] { new { deviceId = "device-1", startTime = Start.ToUnixTimeMilliseconds(),
            endTime = Start.AddHours(1).ToUnixTimeMilliseconds(), energyChargedTotalWh = 3500, solarEnergyChargedWh = 0 } }
    };

    private static string Token(string userId) =>
        "header." + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { user_id = userId })))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".signature";

    private static OhmeChargingService Service(HttpClient client, TimeProvider clock, string? deviceId = null) => new(
        new ClientFactory(client), Options.Create(new OhmeOptions
            { Enabled = true, Email = "test@example.invalid", Password = "test-password",
                FirebaseApiKey = "test-project-key", DeviceId = deviceId }), clock);
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}

internal sealed class CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => callback(request, cancellationToken);
}

internal sealed class ClientFactory(HttpClient client) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => client;
}

internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}
