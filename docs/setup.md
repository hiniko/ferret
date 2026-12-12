# Setup

The default path is EF Core: Ferret manages hydration, schema, and reindexing, and your
application code talks to one interface, `IFerretQueryService`. Dapper gets the same interface
via `AddFerretDapper()`; bring-your-own-session is the lower-level option for stacks Ferret has
no adapter for — both in [docs/advanced.md](advanced.md).

> Adding Ferret to an app you already have, rather than starting fresh? See
> [docs/integration.md](integration.md).

## EF Core

```csharp
services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
services.AddFerret(opts => opts
    .ScanAssembly(typeof(Product).Assembly)
    .UseTrigramSearch());          // + UseFullTextSearch / UseVectorSearch / UseHybridSearch
services.AddFerretEntityFrameworkCore<AppDbContext>();
```

`ScanAssembly` is chainable — call it once per assembly in a multi-project solution:

```csharp
services.AddFerret(opts => opts
    .ScanAssembly(typeof(Product).Assembly)
    .ScanAssembly(typeof(Article).Assembly)
    .UseTrigramSearch());
```

Schema is emitted from your `[Searchable]` attributes — see [migrations.md](migrations.md).
Inject `IFerretQueryService` (`Ferret.Abstractions.Querying`) and query:

```csharp
public sealed class ProductsController(IFerretQueryService search) : ControllerBase
{
    [HttpGet]
    public Task<OffsetResult<Product>> Get(CancellationToken ct) =>
        search.SearchOffsetAsync<Product, Guid>(query, ct);
}
```

Cursor mode is `search.SearchCursorAsync<...>`, returning `CursorResult<T>`. Both are the
only query methods on `IFerretQueryService`, alongside `MultiSearchAsync` — see
[multisearch.md](multisearch.md).

### Cursor sorts and NULLs

A cursor page is a range read, so a cursor sort column must be non-null or declare where its
NULLs go:

```csharp
[Sortable(Nulls = Nulls.Last)] public DateTime? ShipBy { get; set; }
```

Placement is absolute: `Last` puts NULLs last in both directions, `First` first in both. PostgreSQL
puts NULLs last ascending and first descending, so each setting matches it in one direction only. A cursor sort on a nullable
column with no declared `Nulls` is a 400 `NotCursorSortable` (`parameter: sort`, `field` the wire
name, message `ship_by: cannot order a cursor page`). A cursor sort may include at most one
nullable column; a second is the same fault. Search cursors (offset-wrapped) follow the same rule.

Nullability comes from the EF model (`IsRequired`/`IsNullable`) first, then the C# declaration;
an unannotated reference type counts as nullable. Declare it truthfully: a column declared
non-null must be `NOT NULL` in the database. If it holds NULLs, an ascending cursor walk silently
ends before the NULL rows, and a page anchored on a NULL row is a 400 `InvalidCursor`. Under
Dapper, a non-null `string` property with a `= ""` initializer can turn a DB NULL into `""`,
hiding the NULL anchor (an empty page rather than a 400); use `= null!` or make the column
`NOT NULL`.

Offset paging accepts any `[Sortable]` column and honours a declared `Nulls`.

A cursor token records the declared `Nulls` of a nullable sort column, so a cursor issued under a
different placement (or by 0.4.0, before `Nulls` existed) is a 400 `InvalidCursor`. Cursors over
non-null sorts are unaffected.

Each cursor page reads at most two index ranges when all sort columns share a direction (mixed
directions keep the OR expansion). Index to match:
- Nullable column leads the sort: `CREATE INDEX ... ON orders (ship_by, id)`.
- Not leading (e.g. sort `category, ship_by, id`): two partial indexes,
  `(category, ship_by, id) WHERE ship_by IS NULL` and `(category, ship_by, id) WHERE ship_by IS NOT NULL`.
  A plain `(category, ship_by, id)` works but walks past rows of the other kind (1534 vs 23 buffers per
  page measured on 200k rows).
- A filter or tenancy column goes first (`(tenant_id, ship_by, id)`), so an equality filter keeps both ranges contiguous.

## Naming strategy

Column and table names come from an `INamingStrategy`, default `SnakeCaseNamingStrategy`
(`GivenName` -> `given_name`). Swap it with `UseNamingStrategy<T>()`:

```csharp
services.AddFerret(opts => opts
    .ScanAssembly(typeof(Product).Assembly)
    .UseNamingStrategy<IdentityNamingStrategy>()
    .UseTrigramSearch());
```

## Dapper and bring-your-own-session

Not using EF Core for queries? `AddFerretDapper()` registers the same `IFerretQueryService`
your controllers already inject, so nothing above the data layer changes. For a stack Ferret
has no adapter for, implement `IFerretSession` yourself. Both are covered in
[docs/advanced.md](advanced.md). Schema generation
(`Ferret.Migrations`, [migrations.md](migrations.md)) works the same way regardless of which
session you query with.
