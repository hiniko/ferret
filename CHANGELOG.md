# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).
Ferret is pre-1.0 — see `VERSIONING.md` for what that means for breaking changes.

## [0.2.0] - Unreleased

### Changed

- **Breaking: net11.0 only.** Pins: `Microsoft.EntityFrameworkCore{,.Relational,.Design,.Sqlite,.InMemory}`
  11.0.0, `Npgsql` 11.0.0, `Npgsql.EntityFrameworkCore.PostgreSQL` 11.0.0,
  `Microsoft.Extensions.{DependencyInjection,Logging,Http}` 11.0.0,
  `Microsoft.AspNetCore.OpenApi` 11.0.0, `Microsoft.OpenApi` 3.11.1,
  `Microsoft.Extensions.AI.Abstractions` 11.0.1.
- **Breaking: `Ferret.Migrations` no longer uses EntityFrameworkCore.ExtensibleMigrations.**
  Remove the `EntityFrameworkCore.ExtensibleMigrations` package reference. Consumers that called
  `new ExtensibleMigrationsDesignTimeServices().ConfigureDesignTimeServices(services)` remove
  that line (or swap it, as below):
  ```diff
  -using EntityFrameworkCore.ExtensibleMigrations;
  +using Ferret.Migrations.DependencyInjection;
  -new ExtensibleMigrationsDesignTimeServices().ConfigureDesignTimeServices(services);
  +new FerretDesignTimeServices().ConfigureDesignTimeServices(services);
  ```
  Registration is **zero-config by default**: a buildTransitive targets file injects a
  `DesignTimeServicesReferenceAttribute` into the startup assembly. Projects with
  `GenerateAssemblyInfo=false`, or that set `FerretAutoDesignTimeServices=false`, must use the
  explicit path (an `IDesignTimeServices` class calling `services.AddFerretMigrations()`, or
  `new FerretDesignTimeServices().ConfigureDesignTimeServices(services)`), otherwise
  `migrations add` emits no Ferret DDL.
- `Ferret.Migrations.Operations.*` / `.Handlers.*` are now internal. Existing migrations are
  unaffected; new migrations render Ferret SQL through EF's own `migrationBuilder.Sql` code
  generation.
- Removing an entity's Ferret annotations now drops its side table (and sync trigger first, so
  Down applies).

### Added

- `FerretDesignTimeServices` (namespace `Ferret.Migrations.DependencyInjection`) and an
  idempotent `services.AddFerretMigrations()`.

### Fixed

- `ferret_reindex_jobs.entity` is now the source table name. Migration-enqueued jobs never
  matched the reindex runner before. Databases migrated by earlier versions have trigger
  functions that still enqueue the type name: regenerate them (`CREATE OR REPLACE` with the
  table name, or drop and re-add the group across two migrations).
- A second `migrations add` no longer drops/re-creates full-text and vector groups.
- A new entity and its side table can be created in one migration.
- .NET 11 circular-dependency error on composite-key auto-fill.

## [0.1.8] - 2026-10-20

### Changed

- **Selectivity-based routing for filtered vector search** (default behavior change):
  filtered vector queries now choose between an index (HNSW) path and an exact-scan path
  based on estimated filter selectivity, instead of always using the index path. New
  `VectorOptions` knobs: `VectorFilterStrategy` (`Auto` / `AlwaysExact` / `AlwaysIndex`),
  `ExactScanThreshold`, `MaxExactScanRows`, and `HnswIterativeScan`. See
  `docs/vector-filtering.md`.
- SQL-building layer (`PagedSqlBuilder`, `SqlFragment`, `EntityMetadata`, `PostgresDialect`)
  is now `internal` (breaking, pre-1.0). These types had no downstream consumers and were
  shipped public by accident.

- Dependency updates: `Microsoft.Extensions.AI.Abstractions` minimum raised 9.7 → 10.11
  (consumers must be on 10.11 or later); EF Core / Npgsql to 10.0.13 / 10.0.3 and
  `Microsoft.Extensions.*` to 10.0.13.
- Releases are now published via NuGet trusted publishing, with GitHub build provenance
  attestations; the attested `.nupkg` files are attached to each GitHub release. See
  `SECURITY.md`.
- The release workflow now mints the tag itself: run it on `main` with a `version` input; no
  pre-pushed tag is needed.

### Fixed

- Vector offset-paging now returns a true `TotalCount`/`HasMore` instead of undercounting
  against the already-LIMIT-bounded KNN subquery. Behavioral note: with a true total count,
  offset-paged **filtered** vector search no longer stays on the pure-HNSW plan — the full
  candidate set must be evaluated to produce the count — so `AlwaysIndex` and `AlwaysExact`
  converge on that path. Cursor paging is unaffected and keeps pure-HNSW characteristics; it
  remains the recommended pagination mode for vector search. See `docs/vector-filtering.md`.
- Re-entrant model building via `UseFerretSearchableAnnotations` inside `OnModelCreating` no
  longer recurses infinitely or drops EF-derived composite key overrides.

### Removed

- Removed the vestigial match-info API surface (breaking, pre-1.0): `SearchMatchInfo`, the
  `match_info` query parameter, and all related request/response plumbing. The feature was
  already dead — every engine result site hardcoded `MatchInfo = null`.

### Added

- Actionable error when a required PostgreSQL extension (`pg_trgm` or `vector`) is missing,
  instead of a raw `PostgresException` escaping. Points at `docs/migrations.md`.
- Full-text search and multisearch coverage in the `Ferret.Samples.ExistingApi` sample.

### Documentation

- Added `SECURITY.md` (vulnerability reporting and release verification).
- Operator table, backend-choice guidance, `IFerretQueryService` xml-docs, and round-trip
  claim scoping.
