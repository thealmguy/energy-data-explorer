using System.ComponentModel.DataAnnotations;
using EnergyDataExplorer.Shared.Models;

namespace EnergyDataExplorer.Api.Models;

/// <summary>Queries complete UK calendar days for the configured local charger's electricity split.</summary>
public sealed record TransportRequest
{
    [Required] public required string OctopusApiKey { get; init; }
    [Required] public required string OctopusAccountNumber { get; init; }
    [Required] public required string ElectricityMpan { get; init; }
    [Required] public required string ElectricitySerial { get; init; }
    [Required, RegularExpression("DIRECT_DEBIT|NON_DIRECT_DEBIT")]
    public string PaymentMethod { get; init; } = "DIRECT_DEBIT";
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
    public TransportPeriod Period { get; init; } = TransportPeriod.Day;
}
