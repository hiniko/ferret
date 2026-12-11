# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).
Ferret is pre-1.0 — see `VERSIONING.md` for what that means for breaking changes.

## [0.4.0] - Unreleased

### Breaking

- **Counting is opt-in.** Set `count=true` / `RequestTotalCount = true` on listing, full-text and trigram queries that show a total. Before, Core counted every query and ignored the flag; the wire `count` parameter and `OffsetApiQuery.Count` now default to `false`. Consumer action: set the flag wherever a total is shown.
- **`OffsetResult<T>.TotalCount` is `int?`**, null when no count ran. Consumer action: handle null (for example `TotalCount ?? 0`, as the ExistingApi sample's `ApiPage` mapping does), or request the count. On the wire, JSON now carries `"totalCount": null` when uncounted and OpenAPI-generated clients see a nullable type (TypeScript `number` becomes `number | null`): regenerate clients or handle null.
- **Vector and hybrid search never count:** `TotalCount` is always null and `RequestTotalCount` is ignored (no error). Consumer action: stop reading `TotalCount` on those searches. `HasMore` comes from one extra fetched row.
- **Core rejects `Limit < 1`** with `FerretQueryException` (field `limit`); before, it was unchecked outside ASP.NET. Consumer action: pass a limit of at least 1.
- **`CursorPayload.SortKeys` is `IReadOnlyList<string?>`;** `null` marks an anchor row whose sort value was SQL NULL (0.3.0 wrote `""`). The cursor version is unchanged, so a cursor minted by 0.3.0 at a NULL anchor fails once with 400 (`InvalidCursorException`) or, on a string column, pages on from `""` and may repeat rows. Consumer action: restart paging without a cursor; code that reads `SortKeys` handles null.

### Added

- `SearchContext.IncludeTotalCount`: when true, a backend's ranking query MUST project `total_count` (`COUNT(*) OVER()`) at ordinal `keyCount`, after the key columns; when false it must not. Custom `ISearchBackend` implementations honour it.

### Changed

- `HasMore` on the listing, full-text, trigram, vector and hybrid offset paths and on the search cursor is taken from one extra fetched row (`limit + 1`), so an exact last page reports `HasMore == false` (and the search cursor hands out no dead next cursor).
- A past-the-end listing page runs no probe query unless counted.
- Vector offset paging no longer evaluates the whole filtered set. `hnsw.ef_search` is raised to cover `offset + limit + 1` (capped at 1000), for vector and for the hybrid vector arm, scoped or not. On the HNSW index path offset paging is approximate; the exact scan orders tied distances by key. The hybrid fused page is ordered by RRF score then key.
- Removed the vector short-page warning log.
- `totalCount` is always present on the wire, `null` when uncounted, even under `WhenWritingNull`. The OpenAPI `count` text says counting is opt-in.
- Keyset cursor ORDER BY spells out `NULLS LAST` (ascending) / `NULLS FIRST` (descending), Postgres's defaults. A user sort on a `Nullable<T>`, `string?` or nullable-oblivious reference-type column takes the expanded OR predicate instead of the row-value comparison. A property declared non-null in C# (`string Name` with nullable reference types enabled) keeps the row-value form, which can seek a btree index, but if it holds NULL in the database, paging still works and takes the null-aware form once a NULL anchor appears (losing the index seek); ascending from a non-null anchor still ends early at the first NULL. Consumer action: annotate nullable sort columns as nullable (`string?`).
- 0.3.0's known limitation "vector with a base filter never uses HNSW" may no longer hold now that the candidates CTE is inlined (it is referenced once). Unverified; pending re-measurement in step 2.
- The internal vector SQL alias is now `ferret_distance`, so an entity column named `distance` works.

### Fixed

- Keyset cursors on nullable sort columns: NULLs sort last ascending and first descending, and paging walks through them forward and backward. Before, a nullable string column ended paging early and other nullable types failed with 400 on every next page.
- Multi-search treats an empty `?limit=` as absent, like offset and cursor.
- A past-the-end vector page no longer embeds the query twice.
- The hybrid candidate depth no longer overflows at very large offsets.
- Duplicate base-filter clauses are applied once (an attribute and the soft-delete convention declaring the same clause), and the `ferret.search.candidates` span's `ferret.filter.count` includes base filters.

### Performance

- Base-filter and field-name reflection is cached per type.
- A non-null string sort keeps the row-value keyset form, which can seek a btree index.

## [0.3.0] - 2026-12-11

### Added

- `UseFerretSchema(schema)` (`FerretRuntimeOptions.FerretSchema`, default `public`): the schema holding Ferret's own tables. A non-`public` schema is created by the Ferret DDL. CLI: `--ferret-schema` on `reindex` and `reindex-status`.
- Migrations read `FerretSchema` from the `AddFerret(...)` configuration: `UseFerretSearchableAnnotations(this, assembly)` (or the `IServiceProvider` overload) writes the model annotation `SearchableAnnotationKeys.FerretSchemaV1` (`Ferret:FerretSchema:v1`) when it is not `public`, and the generated DDL creates the jobs / vector registry tables there and enqueues into them. `SearchIndexDefinition.Schema` records the indexed table's schema.
- `UseEfModelNaming()` (`AddFerretEntityFrameworkCore<TContext>(o => o.UseEfModelNaming())`, also on `AddFerretEntityFrameworkQueryService`): table, schema and column names come from the EF model via the new `IEntityNamingSource` / `EntityNaming`; `EntityNaming` also carries `ForeignKeyColumnByNavigation`, so join-hop FK columns (including shadow and differently named FKs) come from the EF model. A `[SearchableEntity(Table/Schema)]` or `[SearchColumn]` value that disagrees with EF throws `InvalidOperationException` when the registry is built. It covers queries and migrations through the DI path (`UseFerretSearchableAnnotations(this, assembly)` with an application service provider); the no-DI `UseFerretSearchableAnnotations(Assembly)` overload cannot see it. EF-default columns such as `"Id"` now migrate and query correctly.
- `UseSourceScoping(SourceScoping)` (`FerretRuntimeOptions.SourceScoping`): `Always` (default) or `WhenFiltered`, controlling whether unfiltered full-text and vector searches join the source table.
- Base-filter declarations: `[BaseFilter(name, property, op)]` on an entity, `IFerretBaseFilterProvider` (singleton, called per query), `FerretOptions.BaseFilters.SoftDelete(property, SoftDeleteKind, name)` convention for entities with that property, `BaseFilters.Disable(name)` app-wide, and `PagedQuery.DisabledBaseFilters` / `MultiSearchQuery.DisabledBaseFilters` (server code only). `BaseFilterResolver` merges them by ordinal name.
- Base filters apply on every path: offset and cursor browse (ids, counts, cursor fingerprints), trigram, full-text, vector and hybrid search, and multi-search. They are ANDed after caller filters through the source scope, skip the `[Filterable]` check (a soft-delete column need not be filterable by callers), and count as filtered under `SourceScoping.WhenFiltered`. A base filter naming an unmapped property throws `InvalidOperationException`. `DisabledBaseFilters` is server-only: no binder sets it from the query string.
- `FerretEntityFrameworkOptions.Hydration` (`EfHydrationOptions.QueryFilters`): `QueryFilterMode.Respect` (default, today's behaviour) or `Ignore`, which hydrates with `IgnoreQueryFilters()` so Ferret's SQL (base filters) is the single source of truth. Under `Respect`, a query's `DisabledBaseFilters` are also passed to EF (`IgnoreQueryFilters(names)`), so a bypassed base filter's same-named EF filter no longer hides the row. `HydrationRequest.IgnoredQueryFilters` carries the names. With `Ignore`, one `Warning` is logged per EF query filter on a Ferret entity (anonymous, or not matched by a base filter of the same name). Deviation from the design ("at startup"): the check runs on the first query per container, because the query service has no startup hook.
- `FerretQueryException` (an `ArgumentException` with `Field` and `Reason`): the one exception type for faults a request can cause. `InvalidCursorException` now derives from it (`Field == "cursor"`, message unchanged).
- `FerretProblemDetailsFilter`, registered by `AddFerretMvcBinding`: an MVC exception filter that maps `FerretQueryException` to a 400 ProblemDetails with a `field` extension (honours the app's `ProblemDetailsFactory` / `CustomizeProblemDetails`).
- Configurable wire field names: `AddFerretAspNetCore(o => o.UseSnakeCaseFieldNames())` / `AddFerretMvcBinding(...)` (or `UseFieldNames(IFerretFieldNameResolver)`; `FerretFieldNames.Identity` is the default). `filter`, `sort` and `fields` take the wire spelling (`campaign_type`), `ToPagedQuery` maps it to the CLR property, and the OpenAPI `filter` / `sort` descriptions list the wire names of `[Filterable]` / `[Sortable]` properties.
- `UsePageNumbering(PageNumbering)` (`PageNumbering.OneBased` default, or `ZeroBased`; `PaginationOptions.PageNumbering`, `FerretRuntimeOptions.PageNumbering`): how offset page numbers are counted. The OpenAPI `page` description follows it.
- `FerretMultiSearch.SearchAsync(MultiSearchApiQuery, MultiSearchEndpointOptions, Action<MultiSearchRequestFilters>?, ct)`: multi-search as a per-request service (registered by `AddFerretAspNetCore` / `AddFerretMvcBinding`), callable from MVC controllers with per-request server-side filters (`filters: f => f.For<Author>(Filters.Eq(...))`, ANDed after the static filters; an unregistered type throws `InvalidOperationException`). `MultiSearchApiQuery` (`q`, `types`, `limit`) is bound in one step by `AddFerretMvcBinding`.
- `IFerretSession.CurrentTransaction` (default `null`; `EntityFrameworkSession` reports the context's current transaction), `DapperSession(DbTransaction, ISqlDialect)` and `DapperHydrator(DbTransaction?)`: run Ferret on a transaction the caller owns. The Dapper session does not dispose the caller's connection.

### Changed

- **Breaking:** cursor fingerprints now include filter values. Cursors minted before 0.3.0, or under different filter values (for example another tenant's authoritative filter), are rejected once with `InvalidCursorException`, so in-flight cursors fail after upgrade. Clients restart without a cursor.
- **Breaking:** `AddFerretAspNetCore` and `AddFerretMvcBinding` gain an optional `Action<FerretAspNetCoreOptions>? configure`. Source-compatible, but the compiled signature changed: recompile consumers.
- **Breaking:** `ToPagedQuery` throws `FerretQueryException` for a filter or sort field that is not a property of `T` (previously the engine threw `InvalidOperationException`). Map it to 400; filter and sort fields must be exact property names (or their wire spelling when a resolver is configured).
- **Breaking:** `AddFerretEntityFrameworkCore<TContext>()` and `AddFerretEntityFrameworkQueryService<TContext>()` gain an optional `Action<FerretEntityFrameworkOptions>? configure`. Source-compatible, but the compiled signature changed: recompile consumers.
- **Breaking:** Ferret's own tables are now always schema-qualified: `"<FerretSchema>".ferret_reindex_jobs` and `"<FerretSchema>".ferret_vector_versions` (default `public`). Set `UseFerretSchema` if yours live elsewhere.
- **Breaking:** changed signatures: `FullTextDdlBuilder.EnsureReindexJobsTable(ferretSchema)`, `EnqueueReindexJob(ferretSchema, ...)`, `DropGroupIndex(sidecarSchema, ...)`, `DropSyncFunctionAndTrigger(..., functionSchema, ...)`, `CreateChangeTrackingFunctionAndTrigger(..., functionSchema, ferretSchema)`, `DropChangeTrackingFunctionAndTrigger(..., functionSchema, ...)`; `VectorDdlBuilder.CreateVersionRegistry(schema)` (now non-nullable); `VectorVersionRegistry.GetActiveAsync` / `UpsertActiveAsync` take a `ferretSchema`. Added `ReindexJobsTableName` and `VersionRegistryTableName`. Callers pass `"public"` to keep today's behaviour.
- Full-text sync and change-tracking functions are created, referenced and dropped in the side-table schema (`SidecarSchema ?? entity schema`); unqualified output is unchanged when that schema is null.
- **Breaking (behaviour):** reindex job and vector registry `entity` is now `schema.table` (`public.<table>` for the default schema), so same-named tables in different schemas no longer collide. Anyone querying `ferret_reindex_jobs` (or `ferret_vector_versions`) by bare table name must match the qualified name instead. A job whose `entity` is not a registered `schema.table` (a bare pre-0.3.0 name, or a name qualified with a schema the runtime registry does not see) still resolves by its table part when exactly one entity has that table; with more than one the job fails with an "ambiguous" error listing the qualified candidates. `dotnet ferret reindex` / `reindex-status` match job rows the same way.
- Migrations qualify the job identity with the EF schema (`ToTable(name, schema)` or `HasDefaultSchema`); the runtime registry sees it only through `[SearchableEntity(Schema = …)]` or `UseEfModelNaming()`, and the CLI reads attributes only. Apps whose schema lives only in EF config should set `[SearchableEntity(Schema = …)]` (or `UseEfModelNaming()`): the table-part fallback above keeps their jobs draining, but only while the table name is unique across registered entities.
- **Breaking (behaviour):** full-text and vector search now resolve candidates through the source table by default (`SourceScoping.Always`), so RLS, base and caller filters bound totals and pages. Untenanted apps with no base filters can opt into `UseSourceScoping(SourceScoping.WhenFiltered)` for the old side-table-only fast path. Under `Always` every vector search goes through filter routing (`FilterStrategy`, `ExactScanThreshold`), so with `Auto` a table (or, under RLS, a tenant) estimated at or below `ExactScanThreshold` rows is ranked by exact scan; an unfiltered scoped search keeps the HNSW index scan otherwise (but see Known limitations: an active base filter makes a search filtered).
- Hybrid search accepts filters (previously `NotSupportedException`). Each arm is restricted before its own top-k: full-text and vector through the source scope, trigram through the predicate.
- **Breaking (behaviour):** hybrid search is source-scoped too under the default `SourceScoping.Always`, so RLS bounds its totals and pages, and a hybrid query with a vector arm goes through vector filter routing (`FilterStrategy`, `ExactScanThreshold`) like vector search: with `Auto`, a table (or tenant) estimated at or below `ExactScanThreshold` rows ranks its vector arm by exact scan, where `EfSearch` no longer applies. Untenanted apps with no base filters that want the old unscoped hybrid path: `UseSourceScoping(SourceScoping.WhenFiltered)`.
- **Breaking:** the public constructors of `EntityFrameworkHydrator` and `EntityFrameworkSession` (both gain an optional `EfHydrationOptions`) and `EntityFrameworkQueryService<TContext>` (now requires `EfHydrationOptions` and `BaseFilterResolver`, optional logger) changed. Resolve the service from DI (`AddFerretEntityFrameworkCore<TContext>` registers `EfHydrationOptions`) or pass the new arguments, and recompile code that constructs them directly.
- **Breaking:** `InvalidCursorException` now derives from `FerretQueryException` (and so `ArgumentException`) instead of `Exception`. Catch order matters if you caught `ArgumentException` before it.
- **Breaking:** user-input faults that were `InvalidOperationException`, `ArgumentException` or `FormatException` are now `FerretQueryException`: a filter on a non-`[Filterable]` field, a disallowed operator, an empty `in`, an unparseable filter or cursor value, a non-`[Sortable]` sort field, a mismatched cursor, `limit` over the maximum or below 1, `after` with `before`, and multi-search blank `q`, `limit < 1` or unknown `types`. Consumer action: map `FerretQueryException` to HTTP 400. Server-supplied clauses (authoritative and base filters, per-entity multi-search filters) that fail the same checks stay `InvalidOperationException`.
- **Breaking:** malformed `filter` / `sort` wire clauses (unknown operator, missing value, unknown sort direction) now throw `FerretQueryException` instead of being silently skipped.
- **Breaking:** `MapFerret` and `MapFerretMultiSearch` no longer turn `InvalidOperationException` / `ArgumentException` into 400. Configuration faults are now 500; only `FerretQueryException` (including `InvalidCursorException`) is 400, as ProblemDetails (`title` "Invalid query") with a `field` extension in the wire spelling. Binding faults (malformed `filter` / `sort`) on `MapFerret` offset and cursor endpoints, previously 500, are now 400 too.
- **Breaking:** `PagedQuery.Page` and `OffsetResult.Page` are 1-based by default, on the wire and in C#; `Page = 0` is rejected with `FerretQueryException` (field `page`, 400 over HTTP). Shift page numbers by one, or call `UsePageNumbering(PageNumbering.ZeroBased)`.
- `MapFerretMultiSearch` is now a thin wrapper over `FerretMultiSearch`. A blank `q` or bad `limit` now returns the standard 400 (title "Invalid query", `field` extension, detail `q: is required` / `limit: ...`) instead of an untitled problem. When a field-name resolver is configured, multi-search hit keys use it; otherwise they still follow the JSON naming policy.
- Every Ferret query command (search, listing, cursor, vector registry read, filter estimate, multi-search batch) now runs in the session's current transaction, so it sees the caller's `SET LOCAL` settings and uncommitted writes.
- **Breaking:** `ReindexAsync` throws `InvalidOperationException` when called inside an open transaction (an open `DbTransaction`, or a `TransactionScope` the connection is enlisted in), because it commits per batch. Call it outside the transaction.
- **Breaking:** `VectorVersionRegistry.GetActiveAsync` gained a required `DbTransaction?` parameter, so it runs inside the caller's transaction. This is a source break for direct callers: pass the session's `CurrentTransaction` (or `null` to keep the old behaviour).
- Without a configured `IFerretFieldNameResolver`, multi-search hit keys follow the minimal-API `JsonOptions`, not MVC's. MVC hosts that serialise snake_case should call `UseSnakeCaseFieldNames()` so hit keys and request field names agree.
- `FerretQueryException` is no longer logged at Error and no longer sets the activity status to Error: it is a client fault (400), not a server failure.

### Fixed

- Keyset cursors on descending or mixed-direction sorts used to re-serve earlier pages instead of advancing; they now advance.
- A `DateTime` filter value ending in `Z` now parses as UTC (`RoundtripKind`) instead of being converted to local time.
- Keyset cursors whose sort already contains a key column paired anchor values with the wrong columns; they now align with the effective ORDER BY.
- Keyset cursors on `DateTime` / `DateTimeOffset` sort keys keep sub-second precision and are culture-independent (anchors use round-trip `O` format). A forged or undecodable cursor value is an `InvalidCursorException` (400), not a `FormatException`.
- `DateTimeOffset` filter values now parse and are normalised to UTC (Npgsql rejects non-zero offsets for `timestamptz`).
- Multi-search projection no longer throws `InvalidCastException` when a `timestamptz` column is projected into a `DateTimeOffset`/`DateTimeOffset?` property (likewise `date` into `DateOnly` and `time` into `TimeOnly`).
- Full-text, vector, hybrid and multi-search queries, and full-text reindex, now read side tables in `SidecarSchema ?? entity schema` and the source table by its schema-qualified name. Entities outside `public` previously returned empty results or failed.
- Migrations: re-emitting the full-text sync trigger (altering a group, or adding a second group to an entity that has one) failed with 42710 "trigger already exists"; it (and the joined-table change-tracking trigger) is now `CREATE OR REPLACE TRIGGER`. A schema name containing the table name or `TBD` is no longer mangled in the trigram index SQL.
- Trigram joined-table hops are schema-qualified when the joined entity has a schema.
- Migrations: trigram indexes, sync and change-tracking functions are created in the entity / side-table schema; migration side-table placement and diff keys agree when a model default schema is set. Trigram index diffs are keyed by `schema.index`, so the same table in two schemas no longer collides. Reindex jobs enqueued by migrations and by change-tracking triggers carry the `schema.table` identity the runtime resolves.
- **Breaking:** entities with a schema (explicit `ToTable(name, schema)` or a model `HasDefaultSchema` set before `UseFerretSearchableAnnotations`) get a drop/create of their trigram index on the next `migrations add`, because the index SQL is now qualified (`ON "schema"."table"`). Review the generated migration; the drop is unqualified as before and the create is `IF NOT EXISTS`. Default-schema entities are unchanged.
- **Upgrade note:** on a pre-0.3.0 database whose sync or change-tracking functions live in `public` (created unqualified) while the side table is in another schema, the old `public` functions stay behind: migrations now create them in the side-table schema, and the sync trigger is re-pointed the next time a migration re-emits it (any full-text group change on that entity). After applying that migration, drop each leftover once no trigger references it: `SELECT p.proname FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public' AND (p.proname LIKE '%\_search\_sync' OR p.proname LIKE '%\_ct') AND NOT EXISTS (SELECT 1 FROM pg_trigger t WHERE t.tgfoid = p.oid);` lists the unreferenced ones. It can also list your own functions with those suffixes: confirm each is a Ferret one (`<table>_search_sync` for a Ferret full-text table, `<owner>_<joined>_ct` for a Ferret joined-table hop) before dropping it with `DROP FUNCTION public."<name>"();` (no `CASCADE`).
- **Upgrade note:** changing `FerretSchema` emits no Ferret operation for already-migrated tables: `ferret_reindex_jobs` / `ferret_vector_versions` are not recreated in the new schema. Move them manually (`ALTER TABLE public.ferret_reindex_jobs SET SCHEMA <new>`) and recreate existing change-tracking functions, whose bodies name the old table; the runtime fails loudly on a missing table otherwise. Changing `FerretSchema` after the jobs table exists (including reverting to `public`) is unsupported.
- Full-text search with a filter (and now every scoped search) failed on a single-column key not named `id` (`column c.id does not exist`); the source-table candidate select now aliases the key to `id`.
- `dotnet ferret reindex-status` without `--group` failed with 42P08 ("could not determine data type of parameter").
- Multi-search filters and scoping now restrict candidates before top-k. A per-entity filter previously applied after `PerEntityLimit`, so a group could come back short or empty, and full-text arms were not bounded by RLS on the source table.
- Vector and hybrid search inside an open EF, Dapper or `TransactionScope` transaction no longer throw ("A transaction is already in progress"). Ferret's `SET LOCAL` settings (`hnsw.ef_search`, iterative scan, the exact-scan timeout) run under a savepoint that is rolled back after the query, so the caller's own `SET LOCAL` values (e.g. an RLS tenant) are visible to Ferret and Ferret's settings do not leak out. A `TransactionScope` the connection did not join (opened before it, or `Enlist=false`) has no transaction block, so Ferret keeps using its own transaction there.

### Known limitations

- A transaction the caller opened with raw `BEGIN`, or a connection enlisted in an outer `TransactionScope` but called under `TransactionScopeOption.Suppress`, is not detected: Ferret then uses its own transaction for vector settings. Pass the `DbTransaction` through the session (`DapperSession(DbTransaction, ...)`, or the EF context's current transaction).
- Single-backend vector search on an entity with an active base filter (every entity the `SoftDelete` convention matches, or any `[BaseFilter]` / provider filter) never uses the HNSW index. The base filter makes the search filtered, so it goes through the `candidates_ids` CTE, which Postgres materialises and joins to the whole sidecar before ranking, in both `SourceScoping` modes (`WhenFiltered` does not help). Cost grows with table size, not with `k`. The hybrid vector arm is unaffected (it uses `EXISTS`). A fix is planned: an index-friendly filtered-vector query shape using pgvector's iterative scan.
- Dapper through DI (`AddFerretDapper`) does not pick up an ambient transaction; construct `DapperSession(DbTransaction, ISqlDialect)` yourself to run Ferret inside one.
- Null values in `[Sortable]` sort keys are not handled on cursor paths. A nullable string key ends paging early; other nullable types give a 400 restart loop. Sort cursor pages on non-null columns.

## [0.2.0] - 2026-12-11

### Changed

- **Breaking: net11.0 only.** Pins: `Microsoft.EntityFrameworkCore{,.Relational}`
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
  explicit path (an `IDesignTimeServices` class calling
  `new FerretDesignTimeServices().ConfigureDesignTimeServices(services)`), otherwise
  `migrations add` emits no Ferret DDL.
- `Ferret.Migrations` no longer depends on `Microsoft.EntityFrameworkCore.Design`. Reference
  `Microsoft.EntityFrameworkCore.Design` in your startup project (standard for `dotnet ef`).
- **Breaking: `services.AddFerretMigrations()` now wraps the registered `IMigrationsModelDiffer`**
  instead of registering ExtensibleMigrations handlers, and throws if no differ is registered yet
  (call it after EF registers its services). Prefer
  `new FerretDesignTimeServices().ConfigureDesignTimeServices(services)`, which skips instead of
  throwing on paths that diff nothing (`dotnet ef dbcontext scaffold`).
- `Ferret.Migrations.Operations.*` / `.Handlers.*` are now internal. Existing migrations are
  unaffected; new migrations render Ferret SQL through EF's own `migrationBuilder.Sql` code
  generation.
- Removing an entity's Ferret annotations now drops its side table (and sync trigger first, so
  Down applies). Side tables are tracked by source table, so renaming or moving the CLR class keeps
  them; renaming the **table** is seen as drop + create of the side table — review generated
  migrations for `DROP TABLE`.

### Added

- `FerretDesignTimeServices` (namespace `Ferret.Migrations.DependencyInjection`).

### Fixed

- `ferret_reindex_jobs.entity` is now the source table name. Migration-enqueued jobs never
  matched the reindex runner before. Databases migrated by earlier versions have trigger
  functions that still enqueue the type name, and leftover type-name jobs that every drain
  re-selects and logs as errors: see "Upgrading from 0.1.x" in `docs/migrations.md` to regenerate
  the functions and clean up the rows.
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
