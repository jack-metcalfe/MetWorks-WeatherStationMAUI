# Copilot Instructions

## Build and test

Run commands from the repository root. The solution and most projects target .NET 10; the MAUI app targets Android and Windows.

```powershell
dotnet restore .\MetWorks_Apps_MAUI_Solutions_WeatherStationMaui.slnx
dotnet build .\MetWorks_Apps_MAUI_Solutions_WeatherStationMaui.slnx -c Debug
```

The solution does not include every project under `tests`, so run the relevant test project explicitly:

```powershell
dotnet test .\tests\MetWorks_DI_Declarative_Loader_Tests\MetWorks_DI_Declarative_Loader_Tests.csproj -c Debug
dotnet test .\tests\MetWorks_Ingest_Transformer_Tests\MetWorks_Ingest_Transformer_Tests.csproj -c Debug
```

Run one xUnit test with `--filter` and its fully qualified name:

```powershell
dotnet test .\tests\MetWorks_Ingest_Transformer_Tests\MetWorks_Ingest_Transformer_Tests.csproj -c Debug --filter "FullyQualifiedName=MetWorks.Ingest.Transformer.Tests.WeatherReadingMuxTests.WhenUdpReadingsArriveThenMuxPublishesConcreteReadingsAndUdpStatus"
```

Build a single non-MAUI project while iterating:

```powershell
dotnet build .\src\MetWorks_Ingest_Transformer\MetWorks_Ingest_Transformer.csproj -c Debug
```

MAUI builds require the corresponding workload. Prefer Android for runtime validation; use the Windows target for desktop work:

```powershell
dotnet build .\src\MetWorks_Apps_MAUI_WeatherStationMaui\MetWorks_Apps_MAUI_WeatherStationMaui.csproj -c Debug -f net10.0-android
dotnet build .\src\MetWorks_Apps_MAUI_WeatherStationMaui\MetWorks_Apps_MAUI_WeatherStationMaui.csproj -c Debug -f net10.0-windows10.0.19041.0
```

Package versions are centralized in `Directory.Packages.props`; project `PackageReference` items normally omit `Version`.

## Architecture

- The MAUI executable is `src/MetWorks_Apps_MAUI_WeatherStationMaui`. `MauiProgram` creates the generated DDI graph, exposes selected DDI instances to MAUI DI, then registers UI pages/ViewModels and composition catalogs. `App` starts asynchronous service initialization and creates one DI-resolved `AppShell`.
- `src/MetWorks_Apps_MAUI_Solutions_WeatherStationMaui_Docs/WeatherStationMaui.yaml` is the authoritative runtime object graph. Building `MetWorks_DdiRegistry` runs the code generator and emits the registry `*.g.cs` files consumed by startup.
- Weather arrives through Tempest UDP, REST, or WebSocket providers. Raw typed packets are published through `IEventRelayBasic`; `SensorReadingTransformer` converts them to unit-safe readings, and `WeatherReadingMux` selects the active source according to freshness and source-mode settings. UI, persistence, logging, metrics, and shipping consume events rather than being called directly by producers.
- Domain contracts and observable reading models live in `MetWorks_Interfaces` and `MetWorks_Models_Observables`. `RedStar_Amounts` and its weather/standard-unit extensions carry values with unit metadata through the domain and UI.
- Persistence is layered: `MetWorks_Data_Sqlite` owns provider-level connections/sessions, while repositories in `MetWorks_Persistence` own feature schemas and operations. Ingestors and long-running workers orchestrate repositories; they must not reach down to connection details or create another feature's schema.
- Raw readings, logs, metrics, station metadata, and shipping state are local-first in SQLite. Stream shippers send NDJSON batches to `/ingest/v1/stream`; COMB GUIDs identify/deduplicate records, while SQLite `rowid` is only the shipping watermark.
- UI navigation uses a small set of host pages. `MainSwipeHostPage` composes logical guest views selected from data-driven device/host catalogs and uses deterministic manual paging rather than `CarouselView`.

## Declarative DI and service lifecycle

- DDI is intentional; do not replace it with runtime reflection or duplicate DDI-managed services in MAUI DI.
- DDI-managed types use a public parameterless constructor plus `InitializeAsync(...)`. Keep dependencies interface-typed where a suitable contract exists, retain `ISettingRepository` in established initializer signatures, and pass a `CancellationToken`.
- `namespace:` in `WeatherStationMaui.yaml` models initializer parameters and accessible properties. Every `instance:` assignment name must exist in that model. Dotted references require the property to be modeled.
- Within `instance:`, dependencies must appear before dependents. A DDI service cannot consume a registration that exists only in MAUI DI. Use `exposeToMauiDi: true` plus an interface mapping when MAUI-created pages or ViewModels need a DDI instance.
- Do not edit `src/MetWorks_DdiRegistry\*.g.cs`. Edit the YAML or generator and rebuild `MetWorks_DdiRegistry`; its MSBuild target regenerates output automatically.
- Follow YamlDotNet's canonical formatting. The codegen tool supports `--formatYaml`, `--checkYamlFormat`, and `--sortInstances`; see `src/MetWorks_Apps_MAUI_Solutions_WeatherStationMaui_Docs/DDI/YAML_CONVENTIONS.md`.
- Derive long-running non-UI services from `ServiceBase`: call `InitializeBase`, launch loops with `StartBackground`, use `LinkedCancellationToken`, call `MarkReady` when usable, and put custom cleanup in `OnDisposeAsync`. Keep MAUI-created pages/ViewModels on constructor injection with readonly non-null dependencies.

## Messaging, settings, and domain conventions

- `IEventRelayBasic` is the canonical public message bus. Register for concrete message types and publish through the relay so the UI, persistence, and metrics paths observe the same behavior. Use `IEventRelayPath` for path/prefix-based setting changes.
- Add a setting consistently in all three places: definitions/defaults in `src/MetWorks_Resource_Store/data/settings.yaml`, its name in `MetWorks_Constants/SettingConstants.cs`, and its group entry in `MetWorks_Constants/LookupDictionaries.cs`. Keep YAML entries lexicographically sorted by `path`.
- Build setting paths with the appropriate `LookupDictionaries.<Name>GroupSettingsDefinition.BuildPath(...)` or `BuildGroupPath()`; do not scatter literal `/services/...` paths.
- Treat secret-marked settings and device override files as sensitive. Do not copy their values into source, tests, logs, documentation, or instructions.
- Persist Tempest/API payloads in their native metric units. Apply user preferences only when constructing `Amount` values for domain models and ViewModels. Raw numeric properties use their real type and a `Value` suffix.
- Preserve provenance and COMB GUID lineage as readings move from packet ingestion through transformation and persistence.
- Prefer domain-first `MetWorks...` namespaces and per-project `GlobalUsings.cs` files.

## SQLite and stream-shipping conventions

- `MetWorks_Data_Sqlite` is the provider boundary. Do not add direct `Microsoft.Data.Sqlite` references to feature/orchestration projects.
- Never embed SQLite DDL in C#. Put scripts under `src/MetWorks_Resource_Store/Ingest/SQLite`, register each as an `EmbeddedResource` with a `LogicalName`, and load it through `ResourceProvider.GetString("Ingest/SQLite/{name}.sql")`.
- Quote SQL identifiers with SQLite-compatible square brackets. Store GUIDs as `TEXT`; add `COLLATE NOCASE` in schema DDL for identifier columns that are compared case-insensitively.
- The repository that owns a table lazily ensures that table's schema, guarded against concurrent calls and delegated through the matching `IDatabaseReadiness`. Higher-level ingestors, shippers, and workers must not initialize schemas they do not own.
- SQLite uses a coordinated/single-connection approach with WAL and `busy_timeout`; background workers should back off on `SQLITE_BUSY`.
- Stream wire format is one JSON object per NDJSON line, posted as `application/x-ndjson` with optional gzip. Source record identity is a COMB GUID; progress in `shipper_state` uses `rowid`. ACK readers accept either `ackedUpToRowId` or `acked_up_to_rowid`.

## UI conventions

- Startup remains `InitializationSplashPage` followed by the `SwipeCarousel` Shell route hosting `MainSwipeHostPage`. Keep host pages data-driven and select guest views by logical names/catalog metadata.
- Ensure XAML remains readable in dark mode. For tabular forecast/history layouts, keep header and row `Grid` column definitions identical; overlay or span extra controls instead of adding mismatched columns.
- Prefer `Amount`/`Unit` properties in weather ViewModels so bindings retain unit metadata.

## Testing conventions

- Prefer tests through the real `IEventRelayBasic` event path. Do not introduce an interface solely to mock a concrete ingestor; expose a concrete `IngestAsync` entry point when direct integration setup is needed.
- DDI tests use YAML under each test project's `fixtures` directory. Generated fixture `*.g.cs` files are test artifacts and are explicitly excluded from compilation.
- When changing DDI wiring, validate both the loader/generator tests and a build of `MetWorks_DdiRegistry`; compile failures often indicate YAML model/signature drift rather than a consumer bug.

Authoritative detail lives in:

- `src/MetWorks_Apps_MAUI_Solutions_WeatherStationMaui_Docs/DDI/YAML_CONVENTIONS.md`
- `src/MetWorks_Apps_MAUI_Solutions_WeatherStationMaui_Docs/SqliteLayering/README.md`
- `src/MetWorks_Apps_MAUI_Solutions_WeatherStationMaui_Docs/LOCAL_FIRST_STREAM_SHIPPING.md`
