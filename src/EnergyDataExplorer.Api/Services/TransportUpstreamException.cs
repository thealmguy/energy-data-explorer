using System.Net;
using System.Text.Json;

namespace EnergyDataExplorer.Api.Services;

public sealed class TransportUpstreamException(string message, int statusCode = 502, TimeSpan? retryAfter = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    public static void CheckResponse(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
            throw new TransportUpstreamException("The data provider is throttling requests. Try again later.",
                503, retryAfter);
        }
        throw new TransportUpstreamException("The data provider rejected the request. Check backend credentials and configuration.");
    }

    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        CheckResponse(response);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new TransportUpstreamException("The data provider returned incompatible JSON.");
        }
    }
}
