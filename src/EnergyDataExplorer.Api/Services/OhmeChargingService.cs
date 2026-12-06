using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnergyDataExplorer.Shared.Models;
using Microsoft.Extensions.Options;

namespace EnergyDataExplorer.Api.Services;

public sealed class OhmeChargingService(
    IHttpClientFactory clientFactory, IOptions<OhmeOptions> options, TimeProvider clock)
    : IOhmeChargingService, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private OhmeOptions _configuration = new()
    {
        Enabled = options.Value.Enabled, Email = options.Value.Email, Password = options.Value.Password,
        FirebaseApiKey = options.Value.FirebaseApiKey, DeviceId = options.Value.DeviceId
    };
    private string? _token;
    private string? _refreshToken;
    private string? _userId;
    private DateTimeOffset _tokenBirth;
    private (DateTimeOffset From, DateTimeOffset To, DateTimeOffset Fetched, IReadOnlyList<ChargingBucket> Data)? _cache;

    public bool IsConfigured => Volatile.Read(ref _configuration).IsConfigured;

    public Task ConfigureAsync(ConfigureOhmeRequest request, CancellationToken cancellationToken) =>
        ReplaceConfigurationAsync(new OhmeOptions
        {
            Enabled = true, Email = request.Email, Password = request.Password,
            FirebaseApiKey = request.FirebaseApiKey, DeviceId = request.DeviceId
        }, cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken) =>
        ReplaceConfigurationAsync(new OhmeOptions(), cancellationToken);

    private async Task ReplaceConfigurationAsync(OhmeOptions configuration, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Volatile.Write(ref _configuration, configuration);
            _token = null;
            _refreshToken = null;
            _userId = null;
            _tokenBirth = default;
            _cache = null;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<ChargingBucket>> GetHistoryAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (from >= to) throw new ArgumentException("The date range must be increasing.");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var config = _configuration;
            if (!config.IsConfigured)
                throw new TransportUpstreamException("Configure Ohme credentials in Settings.", 503);
            if (_cache is { } cached && cached.From == from && cached.To == to
                && clock.GetUtcNow() - cached.Fetched < TimeSpan.FromMinutes(5))
                return cached.Data;

            await AuthenticateAsync(config, cancellationToken);
            var path = $"https://api.ohme.io/v1/chargeSessions/summary/users/{Uri.EscapeDataString(_userId!)}" +
                $"?endTs={to.ToUnixTimeMilliseconds()}&granularity=HOUR&startTs={from.ToUnixTimeMilliseconds()}";
            using var request = PrivateRequest(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Firebase", _token);
            request.Headers.UserAgent.ParseAdd("EnergyDataExplorer/1.0");
            using var response = await clientFactory.CreateClient("ohme").SendAsync(request, cancellationToken);
            using var json = await TransportUpstreamException.ReadJsonAsync(response, cancellationToken);
            var data = ParseHistory(json.RootElement, from, to);
            _cache = (from, to, clock.GetUtcNow(), data);
            return data;
        }
        finally { _gate.Release(); }
    }

    private async Task AuthenticateAsync(OhmeOptions config, CancellationToken ct)
    {
        if (_token is not null && clock.GetUtcNow() - _tokenBirth < TimeSpan.FromMinutes(45)) return;
        var refresh = _refreshToken is not null;
        var url = refresh
            ? "https://securetoken.googleapis.com/v1/token"
            : "https://www.googleapis.com/identitytoolkit/v3/relyingparty/verifyPassword";
        using var request = PrivateRequest(HttpMethod.Post, $"{url}?key={Uri.EscapeDataString(config.FirebaseApiKey)}");
        request.Content = new FormUrlEncodedContent(refresh
            ? new Dictionary<string, string> { ["grantType"] = "refresh_token", ["refreshToken"] = _refreshToken! }
            : new Dictionary<string, string>
            {
                ["email"] = config.Email, ["password"] = config.Password, ["returnSecureToken"] = "true"
            });
        using var response = await clientFactory.CreateClient("ohme-auth").SendAsync(request, ct);
        using var json = await TransportUpstreamException.ReadJsonAsync(response, ct);
        try
        {
            var token = json.RootElement.GetProperty(refresh ? "id_token" : "idToken").GetString();
            var refreshToken = json.RootElement.GetProperty(refresh ? "refresh_token" : "refreshToken").GetString();
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(refreshToken))
                throw new FormatException();
            var parts = token.Split('.');
            if (parts.Length != 3) throw new FormatException();
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
            using var decoded = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            var userId = decoded.RootElement.GetProperty("user_id").GetString();
            if (string.IsNullOrWhiteSpace(userId)) throw new FormatException();
            _token = token;
            _refreshToken = refreshToken;
            _userId = userId;
            _tokenBirth = clock.GetUtcNow();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            throw new TransportUpstreamException("Ohme authentication returned an incompatible identity.");
        }
    }

    private static IReadOnlyList<ChargingBucket> ParseHistory(
        JsonElement root, DateTimeOffset from, DateTimeOffset to)
    {
        try
        {
            if (root.GetProperty("granularity").GetString() != "HOUR")
                throw new FormatException();
            var rows = root.GetProperty("stats").EnumerateArray().Select(row => new ChargingBucket(
                DateTimeOffset.FromUnixTimeMilliseconds(row.GetProperty("startTime").GetInt64()),
                DateTimeOffset.FromUnixTimeMilliseconds(row.GetProperty("endTime").GetInt64()),
                row.GetProperty("energyChargedTotalWh").GetDecimal() / 1000m,
                row.GetProperty("solarEnergyChargedWh").GetDecimal() / 1000m,
                row.GetProperty("deviceId").GetString())).ToList();

            foreach (var row in rows)
            {
                if (row.Start < from || row.End > to || row.End - row.Start != TimeSpan.FromHours(1)
                    || row.Start.UtcDateTime.Minute != 0 || row.Start.UtcDateTime.Second != 0
                    || row.Start.Ticks % TimeSpan.TicksPerSecond != 0
                    || row.EnergyKwh < 0 || row.SolarEnergyKwh < 0 || row.SolarEnergyKwh > row.EnergyKwh)
                    throw new FormatException();
            }
            rows.Sort((a, b) => a.Start.CompareTo(b.Start));
            if (rows.Zip(rows.Skip(1)).Any(pair => pair.First.End > pair.Second.Start))
                throw new FormatException();
            return rows;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException
            or InvalidOperationException or ArgumentOutOfRangeException)
        {
            throw new TransportUpstreamException("Ohme history has incompatible units, hourly boundaries or overlapping data.");
        }
    }

    internal static HttpRequestMessage PrivateRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Options.Set(new HttpRequestOptionsKey<bool>("EnergyDataExplorer.PrivateRequest"), true);
        return request;
    }

    public void Dispose() => _gate.Dispose();
}
