# Repository instructions

## Build and run

This is a single ASP.NET Core executable targeting `net10.0`, with
`Microsoft.Data.Sqlite` for persistence. Run commands from the repository root.
The solution, project, and project directory names contain a literal apostrophe;
use double quotes around their paths in shell commands.

```sh
dotnet restore "ClassOne'.sln"
dotnet build "ClassOne'.sln" --no-restore

# Interactive console, web server, and price monitor together.
CLASSONE_DATABASE_PATH="$PWD/people.dev.db" ASPNETCORE_URLS=http://localhost:8080 \
  dotnet run --project "ClassOne'/ClassOne'.csproj"

# Price monitor only: no web server or console menu.
CLASSONE_DATABASE_PATH="$PWD/people.dev.db" \
  dotnet run --project "ClassOne'/ClassOne'.csproj" -- --monitor-only

# Headless website and monitor: no console menu.
CLASSONE_DATABASE_PATH="$PWD/people.dev.db" ASPNETCORE_URLS=http://localhost:8080 \
  dotnet run --project "ClassOne'/ClassOne'.csproj" -- --web-only

# Console only: edit a running service's database without another host or monitor.
CLASSONE_DATABASE_PATH="$PWD/people.dev.db" \
  dotnet run --project "ClassOne'/ClassOne'.csproj" -- --console-only
```

Docker deployment and storage instructions are in `README.md`.
`docker compose up --build -d` starts the headless service with persistent data.
Run `python3 tests/smoke.py --image julegave:1.2.0` after building that image,
or `python3 tests/smoke.py --dll ./publish/ClassOne.dll` after a local publish.
Use `--case web`, `--case console`, or `--case monitor` for one scenario;
each scenario first seeds a temporary catalog through the console.
The image needs ICU for Danish price parsing; retain a globalization-enabled
runtime and non-root write access to `/data`.

The normal mode needs interactive stdin; console action `0` stops the app.
In console-only mode, action `0` or EOF exits only the editing process.
Without a URL environment setting, it binds to `http://0.0.0.0:80`.
`Program.Main` passes neither its arguments to `WebApplication.CreateBuilder`
nor to `Host.CreateApplicationBuilder`; configure the web URL through
`ASPNETCORE_URLS`, not an application `--urls` argument.

## HTTP checks

With the normal app running on port 8080, execute individual requests from
`ClassOne'/ClassOneReadOnly.http`, or use:

```sh
curl --fail-with-body http://localhost:8080/api/read-only/people
# Replace 1 with an ID returned by the people endpoint.
curl --fail-with-body http://localhost:8080/api/read-only/people/1/gifts
# The missing-person request should return HTTP 404.
curl -i http://localhost:8080/api/read-only/people/0/gifts
```

Use console actions `1`, `2`, and `3` to add people, add gifts, and remove gifts
when preparing or checking catalog data.

## Architecture

- `Class1.cs` contains `Program` and the writable `SqliteStore`. Startup
  initializes the database before starting either host. Normal mode runs the
  console menu alongside ASP.NET Core. Console-only mode reuses that menu
  without starting a host; all other modes register `APISearch` as a hosted
  background service.
- `ClassOneDatabasePath.Get()` in `ClassOneReadOnlyStore.cs` is the shared path
  resolver. `CLASSONE_DATABASE_PATH` overrides the default
  `LocalApplicationData/ClassOne/people.db`; relative overrides resolve against
  the working directory.
- The HTTP layer depends on `IClassOneReadOnlyStore`, implemented with SQLite
  read-only connections. `ClassOneReadOnlyEndpoints.cs` exposes people and a
  person's gifts. A missing person returns 404; an existing person without
  gifts returns a successful response with an empty gifts list.
- `/` serves `website.html` from `AppContext.BaseDirectory`; the project copies
  it to the output directory. This is a single HTML file with inline CSS and
  vanilla JavaScript, fetching the same-origin read-only endpoints.
- `APISearch` retrieves product pages, combines PriceRunner HTML offers with
  Schema.org Product JSON-LD offers, and selects the lowest parseable price.
  It checks saved products immediately and then hourly, fetching once per
  case-insensitively grouped source page and updating all corresponding gifts.

## Cross-cutting conventions

- Keep catalog mutations in the console/writable store and automated monitor;
  the existing website and `/api/read-only` endpoints are read-only.
- `PriceRunnerPageUrl` is the original product page used for monitoring;
  `PriceRunnerUrl` is the selected offer or manually supplied gift link shown
  to the user. Despite their names, both can refer to retailer pages. Refreshes
  update `Price` and `PriceRunnerUrl`, not the source page. Gifts without a
  source page are not monitored.
- Schema compatibility is handled in `SqliteStore.Initialize()` using
  `CREATE TABLE IF NOT EXISTS`, `PRAGMA table_info`, and conditional
  `ALTER TABLE`. Preserve existing databases when extending the schema.
  Writable connections enable foreign keys; gifts reference people with
  `ON DELETE CASCADE`. SQL values use named parameters, not interpolation.
- Writer/monitor prices are `float` stored as SQLite `REAL`; API gift prices
  are read as `double`. `APISearch.TryParsePrice` uses `da-DK` formatting;
  JSON-LD numeric parsing tries invariant formatting before Danish formatting,
  and JSON-LD offers require DKK. Preserve this distinction when changing
  price extraction.
- API response records serialize to camelCase properties consumed directly
  by `website.html`, including `priceRunnerUrl`. Coordinate DTO and browser
  changes. Render catalog text with `textContent` and DOM creation; external
  gift links use `noopener noreferrer`.
- Browser-facing copy is Norwegian (`lang="no"`), while console prompts and
  server diagnostics are English. Keep those existing language boundaries.
- Product lookup failures are reported to the console and allow manual entry;
  monitor failures are logged per source page. HTTP 202 is explicitly treated
  as unavailable product content, not a successful lookup. Host cancellation
  is distinguished from request timeouts.
