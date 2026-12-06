using System.Net;
using EnergyDataExplorer.Api.Models;
using EnergyDataExplorer.Api.Services;
using EnergyDataExplorer.Shared.Models;
using Microsoft.AspNetCore.Mvc;

namespace EnergyDataExplorer.Api.Controllers;

[ApiController]
[Route("api/transport")]
public sealed class TransportController(
    IHostEnvironment environment, TimeProvider clock,
    IOhmeChargingService ohme, IOctopusEnergyService octopus, IOctopusTariffService tariffs,
    ITransportAnalysisService analysis, ILogger<TransportController> logger) : ControllerBase
{
    private bool IsLocal => environment.IsDevelopment()
        && HttpContext.Connection.RemoteIpAddress is { } address
        && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
        && IsLocalOrigin();

    private bool IsLocalOrigin()
    {
        if (!Request.Headers.TryGetValue("Origin", out var origins)) return true;
        if (origins.Count != 1 || !Uri.TryCreate(origins[0], UriKind.Absolute, out var origin)
            || origin.UserInfo.Length != 0 || (origin.Scheme != "http" && origin.Scheme != "https"))
            return false;
        return origin.Host == "localhost"
            || (IPAddress.TryParse(origin.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
    }

    /// <summary>Returns non-sensitive status for the optional local-only transport feature.</summary>
    [HttpGet("status")]
    [EndpointSummary("Returns availability of the optional local-only Ohme transport feature.")]
    [ProducesResponseType<TransportStatus>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<TransportStatus> GetStatus()
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsLocal)
            return Problem(statusCode: 503, title: "Transport is available only on an enabled local Development instance.");
        return Ok(new TransportStatus(ohme.IsConfigured));
    }

    /// <summary>Sets the local backend's in-memory Ohme credentials and clears previous account data.</summary>
    [HttpPut("configuration")]
    [EndpointSummary("Configures Ohme from Settings without returning or persisting credentials.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Configure(
        [FromBody] ConfigureOhmeRequest request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsLocal)
            return Problem(statusCode: 503, title: "Ohme credentials can only be configured on a local Development instance.");
        await ohme.ConfigureAsync(request, cancellationToken);
        return NoContent();
    }

    /// <summary>Clears runtime Ohme credentials, authentication tokens and cached history.</summary>
    [HttpDelete("configuration")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Disconnect(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsLocal)
            return Problem(statusCode: 503, title: "Ohme credentials can only be cleared on a local Development instance.");
        await ohme.DisconnectAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Returns hourly-allocation electricity cost estimates for complete UK calendar days.</summary>
    [HttpPost("summary")]
    [EndpointSummary("Estimates home EV versus non-EV electricity costs from hourly Ohme history.")]
    [ProducesResponseType<TransportSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<TransportSummary>> GetSummary(
        [FromBody] TransportRequest request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsLocal || !ohme.IsConfigured)
            return Problem(statusCode: 503, title: "Configure Ohme in Settings on a local Development instance.");

        var first = TransportCalendar.LocalDate(request.From);
        var last = TransportCalendar.LocalDate(request.To);
        var today = TransportCalendar.LocalDate(clock.GetUtcNow());
        if (request.From != TransportCalendar.LocalMidnight(first)
            || request.To != TransportCalendar.LocalMidnight(last)
            || last <= first || last.DayNumber - first.DayNumber > 366 || last > today
            || !Enum.IsDefined(request.Period))
        {
            ModelState.AddModelError("Range", "Choose 1 to 366 complete UK calendar days, ending no later than today.");
            return ValidationProblem(ModelState);
        }
        try
        {
            var importTask = octopus.GetPrivateConsumptionAsync(request.OctopusApiKey,
                new MeterConfiguration(request.ElectricityMpan, request.ElectricitySerial),
                request.From, request.To, cancellationToken);
            var historyTask = ohme.GetHistoryAsync(request.From, request.To, cancellationToken);
            var pricingTask = tariffs.GetPricingAsync(request.OctopusApiKey, request.OctopusAccountNumber,
                request.ElectricityMpan, request.PaymentMethod, request.From, request.To, cancellationToken);
            await Task.WhenAll(importTask, historyTask, pricingTask);
            return Ok(analysis.Analyse(request.From, request.To, request.Period,
                await importTask, await historyTask, await pricingTask));
        }
        catch (TransportUpstreamException ex)
        {
            logger.LogWarning("Transport provider failed with status {StatusCode}.", ex.StatusCode);
            if (ex.RetryAfter is { } retry)
                Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString();
            return Problem(statusCode: ex.StatusCode, title: ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Transport provider timed out.");
            return Problem(statusCode: 504, title: "A data provider timed out.");
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Transport provider connection or authentication failed.");
            return Problem(statusCode: 502, title: "A data provider could not complete the request.");
        }
        catch (System.Text.Json.JsonException)
        {
            logger.LogWarning("Transport provider returned incompatible consumption JSON.");
            return Problem(statusCode: 502, title: "A data provider returned incompatible consumption data.");
        }
    }
}
