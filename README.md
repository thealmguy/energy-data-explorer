# energy-data-explorer
Things to help explore and analyse energy data from common APIs

## Developer workflow

Before starting development, ensure you have an up to date main branch. This repository uses trunk-based development, though short-lived branches may be used for low confidence, experimental work that is likely to be scrapped. For development, use a TDD-Mutant-Refactor approach wherever possible. Make small iterative and incremental changes. You can commit and push, but ensure all tests are green and build is error-free. There is currently no server-side CI or deployment (coming soon).

## Local Ohme transport view

The optional **Transport** page compares reported home charging with whole-home
electricity import and estimates EV/non-EV electricity costs using historical
Octopus rates. It is a read-only, independent C# implementation of the protocol
used by [ohmepy](https://github.com/dan-r/ohmepy) at
`cfdb2a1638450895d2477005eac8c0bbcecedb17` (1.9.3). No Python runtime, charger
control, background polling or persistent storage is added.

This is an **unofficial integration**, not an Ohme-supported API. Review Ohme's
current terms before use; API changes or account restrictions can stop access.
The protocol is source-verified and covered by synthetic tests, but live history
retention, timestamp/measurement semantics and account compatibility still need
validation against a known charging period. Incompatible schemas fail explicitly.

### Configuration

Enter your Ohme email, password and Firebase project key in the **Ohme charging**
section of Settings, then select **Save Settings**. This enables the integration
on the local backend without editing configuration files. All three fields are
required together. Leaving every Ohme field blank keeps the existing connection;
the optional device ID is currently ignored. Credentials are checked when
charging history is first fetched, not when the form is saved.

The password and project key are masked, submitted to the backend once and
cleared from the form after saving. They are not retained in AppSettings,
browser storage or settings responses. The single-user backend holds the
credentials in memory. Changing credentials clears old tokens and cached history.
Select **Disconnect Ohme** and save to clear runtime credentials and history.
After an API restart, re-enter credentials unless backend defaults are configured.

Backend user secrets or environment variables (nested keys use `__`) remain an
optional alternative. Do not put credentials in committed JSON:

```powershell
dotnet user-secrets set "Ohme:Enabled" "true" --project .\src\EnergyDataExplorer.Api
dotnet user-secrets set "Ohme:Email" "<your-ohme-email>" --project .\src\EnergyDataExplorer.Api
dotnet user-secrets set "Ohme:Password" "<your-ohme-password>" --project .\src\EnergyDataExplorer.Api
dotnet user-secrets set "Ohme:FirebaseApiKey" "<ohme-firebase-project-key>" --project .\src\EnergyDataExplorer.Api
```

The Firebase project key must match the project used by the reviewed ohmepy
version; consult its pinned
[configuration source](https://github.com/dan-r/ohmepy/blob/cfdb2a1638450895d2477005eac8c0bbcecedb17/ohme/const.py).
It is not your Octopus API key. No project key or account credential is embedded
in this application. As a temporary single-charger workaround, Transport uses
account-wide hourly totals, including rows with a null device ID. `Ohme:DeviceId`
does not filter history. Use this only when the account's history contains your
single home charger; other chargers' usage would also be counted as home charging.
Unit, hourly-boundary and overlapping-data validation remains enabled.

Configure the electricity meter, API key, **Octopus account number** and payment
method in Settings. Direct debit is the default; select non-direct debit if
applicable. Account number/payment method can also be provided through
`EnergySettings:OctopusAccountNumber` and `EnergySettings:OctopusPaymentMethod`
(`DIRECT_DEBIT` or `NON_DIRECT_DEBIT`). Ohme passwords are only present in the
input form and configuration request; tokens are never sent to the browser.

Run the existing Aspire AppHost in Development, or run the API and Web projects
locally using their HTTPS profiles. New Transport endpoints require
**Development and a loopback peer** and are disabled in other environments,
even if configured through Settings. Saving Ohme credentials explicitly enables
history retrieval. They must not be exposed
through an unauthenticated public reverse proxy; authenticated remote/App Service
access is not part of this feature. CORS does not provide access control.
The browser API base URL must point to this local API.
Transport requests with an Origin header also require a localhost/loopback
HTTP(S) origin; remote web pages cannot use the development wildcard CORS policy
to retrieve the configured account's charging history.

### Interpretation

- Select 1-366 complete UK calendar days; default is the previous 30 complete
  days. Ohme may provide less history. Hour/day/week/month/year rollups use UK
  reporting boundaries; hourly labels include offsets at DST changes.
- Transport energy and cost charts use stacked bars. Whole-home import is
  shown separately alongside the charging/non-EV energy stack to avoid
  double-counting; EV/non-EV cost estimates share a stack.
- Ohme HOUR summaries are converted from Wh to kWh. They do not establish
  charging timing within the hour. Charging is compared with total hourly
  import, not each half-hour separately. EV cost uses the average of the two
  half-hour unit rates; actual import cost uses measured half-hour consumption.
  Non-EV energy is hourly import minus charging, and estimated non-EV cost is
  actual import cost minus estimated EV cost. Uneven import and changing rates
  can produce negative residual non-EV cost estimates.
- Charging is assumed to be grid-side home charging **without solar or a home
  battery**. Unexpected solar energy, reported charging exceeding total hourly
  import, missing data or incompatible intervals withhold the affected split,
  rather than clipping it or forcing totals to agree. Uneven half-hour import
  alone does not withhold the split.
- Omitted charging buckets are unknown, not zero. Every total indicates
  coverage; import, reported charging and valid split totals may cover
  different subsets. Null means unavailable, not zero cost.
- Historical single-register import agreements, VAT-inclusive rates and
  standing charges are retrieved from Octopus, including pagination and
  negative rates. Economy 7/export accounting is unsupported. Intelligent
  standard-rate estimates **exclude discounted dispatch overrides** and carry
  a warning; these are not bill-exact prices.
- Electricity standing charges are shown separately, once per covered UK day.
  Gas, away-from-home charging and other transport costs are not included.
- Cost arithmetic preserves decimal precision and only display values are
  rounded to GBP. This estimates attribution, not supplier billing rounding.
- Credentials/tokens and the latest requested history live in memory. History
  is cached for five minutes. Settings changes take effect immediately; changes
  to backend defaults require an API restart. A restart/disconnect clears runtime
  overrides; backend defaults, if present, are reloaded on restart.

### Validation

Use the existing .NET 10/xUnit v3 tests and
[Transport.http](src/EnergyDataExplorer.Api/Transport.http) for local API requests
with your own uncommitted values. TestServer integration tests use mocked
providers, never an actual account. A user-authorised live comparison against
Ohme Usage and an Octopus statement is still required before treating the
measurement assumptions as verified.

### Dependencies and build

The solution targets .NET 10. `global.json` selects the latest installed stable
.NET 10 SDK feature band, preventing an installed .NET 11 SDK from being selected.
ASP.NET Core packages are pinned to `10.0.15`; other dependencies use their latest
stable .NET 10-compatible releases, including Aspire `17.0.1`.
The obsolete Aspire AppHost SDK and `AddProject` API are replaced by explicit
`Aspire.Hosting.AppHost`/`Aspire.Hosting.Dotnet` packages and `AddDotnetProject`.
Aspire 17 requires the matching [Aspire CLI](https://aspire.dev/get-started/install-cli/)
bundle for local orchestration; use `aspire run` to launch the AppHost.
The deprecated `xunit` package is replaced by `xunit.v3.mtp-off` `4.0.4`.
This is xUnit v3's VSTest-compatible variant, preserving the existing Azure DevOps
`XPlat Code Coverage` collector.
Moq uses an explicit version rather than a wildcard.

#### Visual Studio

Open `energy-data-explorer.slnx`, select **API and Web (HTTPS)** in the startup
project/profile dropdown, then press **F5** (or **Ctrl+F5** without debugging).
The shared `energy-data-explorer.slnLaunch` profile starts the API first at
`https://localhost:7071` and the Web app at `https://localhost:7133`, using each
project's `https` launch profile. Only the Web app opens a browser. The Aspire
AppHost is not started by this profile, so no Aspire CLI is required.

If the profile is not visible, enable **Multi-Project Launch Profiles** under
**Tools > Options > Preview Features** (under **Environment** in Visual Studio
2022 17.11+), then reopen the solution. On a new checkout, select the profile
once; Visual Studio remembers the selection locally.
Stop any separately running API/Web servers before launching to avoid port
conflicts.

#### Command line

To run without Aspire, start both projects in separate terminals:

```powershell
dotnet run --project .\src\EnergyDataExplorer.Api --launch-profile https
dotnet run --project .\src\EnergyDataExplorer.Web --launch-profile https
```

The browser calls the API at `https://localhost:7071`, as configured in the Web
project's `wwwroot/appsettings.json`. Running only the Web project does not start
the API; postcode lookup and other API calls will fail with `Failed to fetch`.
Restart running development servers after package updates and reload the browser.

```powershell
dotnet restore .\energy-data-explorer.slnx
dotnet build .\energy-data-explorer.slnx --no-restore --configuration Release
dotnet test .\energy-data-explorer.slnx --no-build --configuration Release --collect:"XPlat Code Coverage"
```
