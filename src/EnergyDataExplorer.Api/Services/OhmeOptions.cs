namespace EnergyDataExplorer.Api.Services;

public sealed class OhmeOptions
{
    public bool Enabled { get; set; }
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FirebaseApiKey { get; set; } = string.Empty;
    public string? DeviceId { get; set; }

    public bool IsConfigured => Enabled
        && !string.IsNullOrWhiteSpace(Email)
        && !string.IsNullOrWhiteSpace(Password)
        && !string.IsNullOrWhiteSpace(FirebaseApiKey);
}
