using EnergyDataExplorer.Api.Services;
using Microsoft.Extensions.Http.Resilience;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddControllers();
builder.Services.AddOpenApi();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (builder.Environment.IsDevelopment())
        {
            policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
        }
        else
        {
            var allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? [];
            policy.WithOrigins(allowedOrigins).AllowAnyMethod().AllowAnyHeader();
        }
    });
});

builder.Services.AddHttpClient("octopus");
builder.Services.AddHttpClient("openmeteo");
builder.Services.AddHttpClient("postcodes");
foreach (var name in new[] { "ohme", "ohme-auth", "octopus-tariffs", "transport-import" })
{
#pragma warning disable EXTEXP0001 // Remove inherited retries, especially for identity/token POSTs.
    builder.Services.AddHttpClient(name, client => client.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
        .RemoveAllLoggers()
        .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
}

builder.Services.Configure<OhmeOptions>(builder.Configuration.GetSection("Ohme"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IOhmeChargingService, OhmeChargingService>();
builder.Services.AddScoped<IOctopusTariffService, OctopusTariffService>();
builder.Services.AddScoped<ITransportAnalysisService, TransportAnalysisService>();

builder.Services.AddScoped<IOctopusEnergyService, OctopusEnergyService>();
builder.Services.AddScoped<IWeatherService, WeatherService>();
builder.Services.AddScoped<IGeocodeService, GeocodeService>();
builder.Services.AddScoped<IEnergyAggregationService, EnergyAggregationService>();
builder.Services.AddScoped<IWeatherAggregationService, WeatherAggregationService>();

var app = builder.Build();

app.MapDefaultEndpoints();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseCors();
app.UseAuthorization();
app.MapControllers();

app.Run();

// Expose Program class for integration testing with WebApplicationFactory
public partial class Program { }
