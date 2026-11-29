# Julegave

A console-managed gift catalog with a read-only website and automatic hourly
price updates from saved product pages.

## Docker

Requires Docker Engine and the Docker Compose plugin.

```sh
docker compose up --build -d
```

Open `http://localhost:8080`. Set `CLASSONE_HTTP_PORT` before running Compose
to choose a different host port. The container runs the website, read-only API,
and one price monitor without requiring stdin.

The SQLite database lives in the `people-data` named volume at
`/data/people.db`. It survives container rebuilds and `docker compose down`.
`docker compose down --volumes` deletes the catalog.

### Manage people and gifts

The website does not edit catalog data. Stop the background service before
starting an interactive instance against the same volume:

```sh
docker compose stop app
docker compose run --rm --service-ports --entrypoint dotnet app ClassOne.dll
# Use the console menu; action 0 exits.
docker compose up -d
```

Overriding the entry point and command omits the image's default `--web-only`
argument and selects normal console mode. Compose supplies stdin and a terminal.
Do not run another monitor against this volume while the web service is running.

### Storage and runtime

The image runs as the non-root `app` user and listens on container port 8080.
The named volume inherits the writable `/data` directory from the image.
If replacing it with a bind mount, give the container user (UID 1654) write
access to the directory and database, including SQLite journal files.

To migrate an existing catalog, stop all writers and copy its database into
the volume as `/data/people.db`, preserving ownership for the `app` user.
Use a consistent SQLite backup rather than copying a live database.

The Ubuntu-based .NET 10 runtime includes ICU: Danish price parsing needs
`da-DK` and must not run in globalization-invariant mode. The published image
contains the HTML frontend and native SQLite dependencies.

### Build and smoke checks

```sh
docker build -t julegave:1.1.0 .
docker compose config --quiet
python3 tests/smoke.py --image julegave:1.1.0
```

Add `--case web`, `--case console`, or `--case monitor` to run one scenario.
Each scenario seeds its own temporary catalog through the console first.

The container smoke check requires Linux host networking and Python 3. It uses
temporary data, exercises interactive product lookup and Danish price parsing,
headless HTTP serving, monitor-only refresh, and persistence across restarts.
The same check runs in GitHub Actions.

## Local .NET execution

Requires the .NET 10 SDK. Paths contain a literal apostrophe; quote them.

```sh
dotnet publish "ClassOne'/ClassOne'.csproj" -c Release -o ./publish
CLASSONE_DATABASE_PATH="$PWD/people.dev.db" ASPNETCORE_URLS=http://localhost:8080 \
  dotnet ./publish/ClassOne.dll --web-only
```

Omit `--web-only` for the interactive console, website, and monitor together.
Use `--monitor-only` for background price updates without the website.
`--web-only` and `--monitor-only` cannot be combined.

Run the smoke check against a local publish:

```sh
python3 tests/smoke.py --dll ./publish/ClassOne.dll
```
