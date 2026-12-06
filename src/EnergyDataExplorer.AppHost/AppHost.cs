var builder = DistributedApplication.CreateBuilder(args);

var api = builder.AddDotnetProject("api", Path.Combine("..", "EnergyDataExplorer.Api", "EnergyDataExplorer.Api.csproj"));

builder.AddDotnetProject("web", Path.Combine("..", "EnergyDataExplorer.Web", "EnergyDataExplorer.Web.csproj"))
    .WithReference(api)
    .WaitFor(api);

builder.Build().Run();
