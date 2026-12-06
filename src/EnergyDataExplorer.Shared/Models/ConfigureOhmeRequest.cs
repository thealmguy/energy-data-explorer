using System.ComponentModel.DataAnnotations;

namespace EnergyDataExplorer.Shared.Models;

/// <summary>Replaces the local backend's in-memory Ohme credentials; never returned by settings endpoints.</summary>
public sealed record ConfigureOhmeRequest
{
    [Required, EmailAddress] public required string Email { get; init; }
    [Required] public required string Password { get; init; }
    [Required] public required string FirebaseApiKey { get; init; }
    public string? DeviceId { get; init; }

    public override string ToString() => nameof(ConfigureOhmeRequest);
}
