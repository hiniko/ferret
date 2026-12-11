# Schema & migrations

Ferret **generates the schema it needs** — extensions, indexes, full-text sidecar tables,
sync functions/triggers, and pgvector columns/indexes — from your `[Searchable]` attributes.
You do not hand-maintain it (though you can; see the [manual reference](#manual-schema-reference)).

Schema generation ships in **`Ferret.Migrations`**, which plugs into EF Core's own migrations
pipeline: `dotnet ef migrations add` writes Ferret's DDL as `migrationBuilder.Sql(...)` calls.

## Install

```bash
dotnet add package Ferret.Migrations
dotnet add package Microsoft.EntityFrameworkCore.Design   # in your startup project
```

`Microsoft.EntityFrameworkCore.Design` is the package `dotnet ef` itself needs in the startup
project; `Ferret.Migrations` does not bring it in.

## Wire it up

Add the annotation hook to `OnModelCreating`. If your solution has entities in more than one
assembly, call it once per assembly:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    // … your usual entity configuration …
    modelBuilder.UseFerretSearchableAnnotations(typeof(Product).Assembly);
    modelBuilder.UseFerretSearchableAnnotations(typeof(Article).Assembly);
}
```

Passing `this` lets Ferret read the naming strategy, backends and options that
`AddFerret(...)` configured, so generated DDL always matches what queries expect.

Without it — the `(assembly)` overload — Ferret falls back to **default**
`TrigramOptions`/`FullTextOptions`/`VectorOptions`. That is fine if your app also uses
defaults, but if you set, say, `UseFullTextSearch(ft => ft.DefaultConfig = "spanish")`,
you get an index built for `english` while queries ask for `spanish`: wrong index, empty
results, no error.

There is also an `(IServiceProvider, Assembly)` overload for cases where you have the
provider directly rather than a context.

### Design-time factory

`dotnet ef` needs to construct your context. By default it boots `Program.cs` to find the
application service provider — which starts your web host and any hosted services, and can
hang migration commands. Give it an `IDesignTimeDbContextFactory<T>` instead and it calls
that directly:

```csharp
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var services = new ServiceCollection();
        services.AddFerret(o => o
            .ScanAssembly(typeof(Product).Assembly)
            .UseTrigramSearch());

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=yourdb;Username=postgres;Password=…")
            .UseApplicationServiceProvider(services.BuildServiceProvider())
            .Options;

        return new AppDbContext(options);
    }
}
```

Mirror your app's `AddFerret(...)` call here so design-time and runtime agree. All three
samples ship one — see `samples/Ferret.Samples.Basic/DesignTimeDbContextFactory.cs`.

Wire the design-time services. **Zero-config by default**: referencing `Ferret.Migrations`
injects a `DesignTimeServicesReferenceAttribute` into your startup assembly at build time, so
`dotnet ef migrations add` picks Ferret up with no code. Projects with
`<GenerateAssemblyInfo>false</GenerateAssemblyInfo>`, or that set
`<FerretAutoDesignTimeServices>false</FerretAutoDesignTimeServices>`, must use the explicit path
instead: create `<YourProjectRoot>/MigrationsDesignTimeServices.cs`:

```csharp
using Ferret.Migrations.DependencyInjection;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

public sealed class MigrationsDesignTimeServices : IDesignTimeServices
{
    public void ConfigureDesignTimeServices(IServiceCollection services)
        => new FerretDesignTimeServices().ConfigureDesignTimeServices(services);
}
```

The class must live in the startup project (EF only runs `IDesignTimeServices` from there).
Calling it twice is harmless, and it composes with other libraries that wrap EF's model differ.
Prefer it over `services.AddFerretMigrations()`: under `dotnet ef dbcontext scaffold` no model
differ is registered, so `AddFerretMigrations()` throws while `FerretDesignTimeServices` skips.

Then scaffold:

```bash
dotnet ef migrations add InitialFerretIndexes
```

This emits, per enabled backend: the required extension(s), trigram GiST `gist_trgm_ops`
indexes, full-text sidecar tables + GIN `tsvector` columns + sync function/trigger, and
pgvector `vector(N)` columns + HNSW indexes + the `ferret_vector_versions` registry.

Down migrations drop the per-entity Ferret objects; extensions, `ferret_reindex_jobs` and
`ferret_vector_versions` are left in place.

Note: the sidecar key column names follow Ferret's naming strategy (snake_case by default),
not EF's mapped column names. Entities whose EF key column name differs from that must align
them; Ferret does not read key column names from the EF model.

Side tables are tracked by their source table, so renaming or moving an entity class keeps
them. Renaming the **table** is seen as a drop + create of the side table (losing embeddings and
forcing a full-text rebuild): review generated migrations for `DROP TABLE`.

### Upgrading from 0.1.x

0.1.x built on `EntityFrameworkCore.ExtensibleMigrations`. Remove that package reference. If you
had an explicit design-time services class, swap the call; otherwise nothing else is needed:

```diff
-using EntityFrameworkCore.ExtensibleMigrations;
+using Ferret.Migrations.DependencyInjection;
-new ExtensibleMigrationsDesignTimeServices().ConfigureDesignTimeServices(services);
+new FerretDesignTimeServices().ConfigureDesignTimeServices(services);
```

Existing migrations are unaffected. Confirm your snapshot carries over cleanly: run
`dotnet ef migrations add FerretUpgradeCheck`, check its `Up`/`Down` are empty apart from
[owner sync trigger re-creates](#owner-sync-trigger-revisions), then `dotnet ef migrations remove`.

Databases migrated by 0.1.x have joined-table trigger functions that enqueue the entity type
name into `ferret_reindex_jobs.entity`; 0.2.0 enqueues the source table name (see the 0.2.0
release notes). Regenerate those functions, either:

- **Drop and re-add the group** across two migrations. This rebuilds the group's side-table
  column and GIN index from scratch (a full backfill).
- **`CREATE OR REPLACE` them in place.** To get the new function SQL, scaffold a throwaway
  migration from an empty snapshot (on a scratch branch, delete `Migrations/` and run
  `dotnet ef migrations add Scratch`), copy the joined-table `CREATE OR REPLACE FUNCTION`
  statements into a `migrationBuilder.Sql(...)` call in a real migration, and discard the branch.

Leftover jobs that name a type rather than a table are re-selected by every reindex drain and
logged as errors. Delete them (then rerun `dotnet ferret reindex` for any group that needs it):

```sql
DELETE FROM ferret_reindex_jobs j WHERE NOT EXISTS (SELECT 1 FROM information_schema.tables t WHERE t.table_name = j.entity);
```

### Owner sync trigger revisions

Ferret records a revision of the generated owner sync trigger in the model snapshot. When a
release changes that trigger, your next `dotnet ef migrations add` re-creates it
(`CREATE OR REPLACE FUNCTION <table>_search_sync()` and its trigger, no backfill) for each entity
whose trigger changed. Nothing else is needed; a migration you add only for this has just those
statements.

- **Revision 1:** an owner edit no longer wipes `[SearchJoin]` text in `Queued` mode. Older owner
  triggers rebuilt the sidecar row from owner columns only, so joined text stayed missing until a
  child row changed. Snapshots from before this revision re-create the owner trigger of every
  entity with a `[SearchJoin]` group. Text an owner edit already wiped stays missing until that
  owner is reindexed: run `dotnet ferret reindex` for those groups
  ([below](#reindex-worker)).

## Reindex modes

Full-text groups choose how the migration backfills (per group via
`[SearchGroup(..., Reindex = ...)]`, or globally via `FullTextOptions.DefaultReindex`):

- **`Inline`** (default) — the migration runs the backfill `INSERT … SELECT` in one
  transaction. Best for small tables and dev.
- **`Concurrent`** — the migration enqueues a row into `ferret_reindex_jobs`, drained by the
  reindex worker ([below](#reindex-worker)) — no long transaction during migration.
- **`Deferred`** — migration emits schema + trigger only; you trigger the backfill.

`ReindexMode` is about the migration's backfill only. After that, writes to the owner table
refresh the sidecar through its trigger, but writes to a `[SearchJoin]` table only enqueue a job
for the [reindex worker](#reindex-worker) unless the join uses `Sync = JoinSyncMode.Inline`
([full-text-search.md](full-text-search.md#joined-tables)).

Vector groups are **explicit-only**: the migration creates the column/index/registry, and you
run `engine.ReindexAsync<T>(session, "<group>")` to populate embeddings (embeddings need an
out-of-process provider the migration can't call).

## Reindex worker

`Ferret.Hosting` provides a `BackgroundService` that drains `ferret_reindex_jobs` (advisory-lock
claim, keyset chunks, batch + throttle, resumable). Register it with
`AddFerretReindexHostedService`. It is required for full-text groups with queued (default)
`[SearchJoin]` columns: without it, joined-table writes are queued but never applied. Services
that run no background workers should use `[SearchJoin(Sync = JoinSyncMode.Inline)]`
([full-text-search.md](full-text-search.md#joined-tables)). Each batch locks its owner rows
`FOR SHARE SKIP LOCKED` (in key order) until the batch commits: it never waits on an owner row.
An owner `UPDATE` that starts during the batch waits for the batch to commit. An owner that
another transaction holds is skipped and re-enqueued as a job for that owner, which the next
drain picks up. If that transaction changed indexed columns, its sync trigger has already
indexed the new text. Without a `ferret_reindex_jobs` table (an `Inline`-only setup reindexed
with `engine.ReindexAsync`) there is nowhere to re-enqueue a held owner, so
the batch locks `FOR SHARE` and waits for it instead, then indexes its committed text. While that
manual reindex runs, an app transaction that updates owners in a different key order can deadlock
with it (`40P01`), and a long one stalls it. Or run it once from the CLI:

```bash
dotnet ferret reindex --entity Product --group content
```

(`Ferret.Tools.Cli` — `dotnet tool`.)

## Manual schema reference

If you take full responsibility for schema, here are the shapes Ferret expects.

### Trigram

```sql
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE INDEX CONCURRENTLY products_name_gist_trgm ON products USING gist (name gist_trgm_ops);
CREATE INDEX CONCURRENTLY products_sku_gist_trgm  ON products USING gist (sku  gist_trgm_ops);
```

### Full-text sidecar

```sql
CREATE TABLE articles_search (
    id          uuid PRIMARY KEY REFERENCES articles(id) ON DELETE CASCADE,
    content_tsv tsvector,
    updated_at  timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_articles_search_content_tsv_gin ON articles_search USING gin (content_tsv);

CREATE OR REPLACE FUNCTION articles_search_sync() RETURNS trigger AS $$
BEGIN
    INSERT INTO articles_search (id, content_tsv, updated_at)
    VALUES (NEW.id,
        setweight(to_tsvector('english', coalesce(NEW.title, '')), 'A') ||
        setweight(to_tsvector('english', coalesce(NEW.body,  '')), 'B'),
        now())
    ON CONFLICT (id) DO UPDATE
    SET content_tsv = EXCLUDED.content_tsv, updated_at = now();
    RETURN NEW;
END $$ LANGUAGE plpgsql;

CREATE TRIGGER articles_search_sync_t
    AFTER INSERT OR UPDATE OF title, body ON articles
    FOR EACH ROW EXECUTE FUNCTION articles_search_sync();
```

For pgvector, the sidecar carries version-stamped `vector(N)` columns + HNSW indexes; see
[vector-search.md](vector-search.md).
