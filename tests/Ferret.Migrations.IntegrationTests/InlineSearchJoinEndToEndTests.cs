using Dapper;
using Ferret.Abstractions;
using Ferret.Core.Backends.FullText;
using Ferret.Core.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace Ferret.Migrations.IntegrationTests;

// #37: [SearchJoin(Sync = JoinSyncMode.Inline)] keeps full-text over a joined table fresh
// without the Ferret.Hosting reindex worker. Two CLR shapes of the same tables let the
// migration differ see a queued <-> inline switch.

[SearchableEntity(Table = "ij_versions")]
public sealed class IjVersion
{
    public Guid Id { get; init; }
    public Guid? ProductId { get; init; }

    [Searchable(Backend = SearchBackend.FullText, Group = "content", Weight = 1.0f)]
    public string Description { get; init; } = "";
}

[SearchableEntity(Table = "ij_products")]
[SearchGroup("content", FullTextConfig = "simple")]
public sealed class IjInlineProduct : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.FullText, Group = "content", Weight = 2.0f)]
    public string Name { get; init; } = "";

    [SearchJoin(ForeignKey = "product_id", Sync = JoinSyncMode.Inline)]
    public IReadOnlyList<IjVersion> Versions { get; init; } = [];
}

[SearchableEntity(Table = "ij_products")]
[SearchGroup("content", FullTextConfig = "simple")]
public sealed class IjQueuedProduct : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.FullText, Group = "content", Weight = 2.0f)]
    public string Name { get; init; } = "";

    [SearchJoin(ForeignKey = "product_id")]
    public IReadOnlyList<IjVersion> Versions { get; init; } = [];
}

public sealed class IjDbContext<TProduct>(DbContextOptions options) : DbContext(options)
    where TProduct : class
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<TProduct>(e =>
        {
            e.ToTable("ij_products");
            e.HasKey("Id");
            e.Property<Guid>("Id").HasColumnName("id");
            e.Property<string>("Name").HasColumnName("name");
            e.Ignore("Versions");
        });
        mb.UseFerretSearchableAnnotations(typeof(IjInlineProduct).Assembly);
    }
}

// The queued product as a snapshot written before the owner sync trigger revision existed.
public sealed class IjLegacyQueuedContext(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<IjQueuedProduct>(e =>
        {
            e.ToTable("ij_products");
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasColumnName("id");
            e.Property(p => p.Name).HasColumnName("name");
            e.Ignore(p => p.Versions);
        });
        mb.UseFerretSearchableAnnotations(typeof(IjQueuedProduct).Assembly);
        var entity = mb.Model.FindEntityType(typeof(IjQueuedProduct))!;
        var json = System.Text.Json.Nodes.JsonNode.Parse((string)entity[Ferret.Migrations.Annotations.SearchableAnnotationKeys.FullTextGroupsV1]!)!;
        json.AsObject().Remove("SyncRevision");
        entity.SetAnnotation(Ferret.Migrations.Annotations.SearchableAnnotationKeys.FullTextGroupsV1, json.ToJsonString());
    }
}

// N:1 inline: many products reference one category row.
[SearchableEntity(Table = "ij_categories")]
public sealed class IjCategory
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.FullText, Group = "content", Weight = 1.0f)]
    public string Name { get; init; } = "";
}

[SearchableEntity(Table = "ij_cat_products")]
[SearchGroup("content", FullTextConfig = "simple")]
public sealed class IjCatProduct : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.FullText, Group = "content", Weight = 2.0f)]
    public string Name { get; init; } = "";

    public Guid? CategoryId { get; init; }

    [SearchJoin(ForeignKey = "category_id", Sync = JoinSyncMode.Inline)]
    public IjCategory? Category { get; init; }
}

public sealed class IjCatDbContext(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<IjCatProduct>(e =>
        {
            e.ToTable("ij_cat_products");
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasColumnName("id");
            e.Property(p => p.Name).HasColumnName("name");
            e.Property(p => p.CategoryId).HasColumnName("category_id");
            e.Ignore(p => p.Category);
        });
        mb.UseFerretSearchableAnnotations(typeof(IjCatProduct).Assembly);
    }
}

[Collection("postgres")]
public class InlineSearchJoinEndToEndTests(PostgresFixture fx)
{
    private const string Entity = "public.ij_products";

    [Fact]
    public async Task Inline_join_refreshes_parent_search_in_the_writing_transaction_without_a_worker()
    {
        await using var conn = await ResetAsync();
        await using var ctx = Context<IjInlineProduct>();
        await ApplyAsync(ctx, null, Model(ctx));

        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        await conn.ExecuteAsync("INSERT INTO ij_products (id, name) VALUES (@a, 'alpha'), (@b, 'beta')", new { a, b });
        var v1 = Guid.NewGuid();

        // INSERT: visible inside the writing transaction, gone on rollback.
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await conn.ExecuteAsync(
                "INSERT INTO ij_versions (id, product_id, description) VALUES (@v1, @a, 'turbocharger')", new { v1, a }, tx);
            (await Matches(conn, a, "turbocharger", tx)).Should().BeTrue();
            await tx.RollbackAsync();
        }
        (await Matches(conn, a, "turbocharger")).Should().BeFalse();

        await conn.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@v1, @a, 'turbocharger')", new { v1, a });
        (await Matches(conn, a, "turbocharger")).Should().BeTrue();
        (await Matches(conn, a, "alpha")).Should().BeTrue();

        // UPDATE of the joined column.
        await conn.ExecuteAsync("UPDATE ij_versions SET description = 'supercharger' WHERE id = @v1", new { v1 });
        (await Matches(conn, a, "supercharger")).Should().BeTrue();
        (await Matches(conn, a, "turbocharger")).Should().BeFalse();

        // Owner-local edit keeps the inline-joined text.
        await conn.ExecuteAsync("UPDATE ij_products SET name = 'gamma' WHERE id = @a", new { a });
        (await Matches(conn, a, "gamma")).Should().BeTrue();
        (await Matches(conn, a, "supercharger")).Should().BeTrue();

        // FK move: child leaves A for B, both owners refresh.
        await conn.ExecuteAsync("UPDATE ij_versions SET product_id = @b WHERE id = @v1", new { v1, b });
        (await Matches(conn, a, "supercharger")).Should().BeFalse();
        (await Matches(conn, b, "supercharger")).Should().BeTrue();

        // DELETE.
        await conn.ExecuteAsync("DELETE FROM ij_versions WHERE id = @v1", new { v1 });
        (await Matches(conn, b, "supercharger")).Should().BeFalse();
        (await Matches(conn, b, "beta")).Should().BeTrue();

        // Multi-row statement aggregates every child of the owner.
        await conn.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@x, @a, 'piston'), (@y, @a, 'crankshaft')",
            new { x = Guid.NewGuid(), y = Guid.NewGuid(), a });
        (await Matches(conn, a, "piston")).Should().BeTrue();
        (await Matches(conn, a, "crankshaft")).Should().BeTrue();

        // Owner delete cascades to children; the statement trigger finds no owner and is a no-op.
        await conn.ExecuteAsync("DELETE FROM ij_products WHERE id = @a", new { a });
        (await conn.QuerySingleAsync<long>("SELECT count(*) FROM ij_products_search WHERE id = @a", new { a })).Should().Be(0);

        (await PendingJobs(conn)).Should().Be(0);
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.ReadCommitted)]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    public async Task Concurrent_child_writes_to_one_owner_do_not_lose_each_others_text(System.Data.IsolationLevel isolation)
    {
        await using var conn = await ResetAsync();
        await using var ctx = Context<IjInlineProduct>();
        await ApplyAsync(ctx, null, Model(ctx));
        var a = Guid.NewGuid();
        await conn.ExecuteAsync("INSERT INTO ij_products (id, name) VALUES (@a, 'alpha')", new { a });

        await using var c1 = new NpgsqlConnection(fx.ConnectionString);
        await using var c2 = new NpgsqlConnection(fx.ConnectionString);
        await c1.OpenAsync();
        await c2.OpenAsync();
        await using var t1 = await c1.BeginTransactionAsync(isolation);
        await using var t2 = await c2.BeginTransactionAsync(isolation);

        await c1.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@id, @a, 'piston')", new { id = Guid.NewGuid(), a }, t1);
        // T2's refresh must wait for T1, then recompute from a snapshot that includes T1's child.
        var second = c2.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@id, @a, 'crankshaft')", new { id = Guid.NewGuid(), a }, t2);
        await Task.Delay(500);
        await t1.CommitAsync();

        if (isolation == System.Data.IsolationLevel.ReadCommitted)
        {
            await second;
            await t2.CommitAsync();
            (await Matches(conn, a, "crankshaft")).Should().BeTrue();
        }
        else
        {
            // A snapshot isolation level cannot see T1's child, so Postgres rejects the
            // refresh's upsert of the row T1 changed rather than losing T1's text.
            (await second.Invoking(t => t).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be("40001");
        }
        (await Matches(conn, a, "piston")).Should().BeTrue();
    }

    [Fact]
    public async Task Switching_queued_to_inline_and_back_swaps_the_joined_trigger()
    {
        await using var conn = await ResetAsync();
        await using var queuedCtx = Context<IjQueuedProduct>();
        await using var inlineCtx = Context<IjInlineProduct>();
        var queued = Model(queuedCtx);
        var inline = Model(inlineCtx);

        await ApplyAsync(queuedCtx, null, queued);
        (await Triggers(conn)).Should().Equal("ij_products__ij_versions_ct_t");

        var a = Guid.NewGuid();
        await conn.ExecuteAsync("INSERT INTO ij_products (id, name) VALUES (@a, 'alpha')", new { a });

        // Queued (default): the write enqueues, the sidecar waits for the worker.
        await conn.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@id, @a, 'turbocharger')", new { id = Guid.NewGuid(), a });
        (await PendingJobs(conn)).Should().BeGreaterThan(0);
        (await Matches(conn, a, "turbocharger")).Should().BeFalse();
        await conn.ExecuteAsync("DELETE FROM ferret_reindex_jobs WHERE entity = @Entity", new { Entity });

        // Up: queued -> inline. The group change backfills, so existing children index too.
        await ApplyAsync(inlineCtx, queued, inline);
        (await Triggers(conn)).Should().Equal(
            "ij_products__ij_versions_ct_t_del", "ij_products__ij_versions_ct_t_ins", "ij_products__ij_versions_ct_t_upd");
        (await Matches(conn, a, "turbocharger")).Should().BeTrue();
        await conn.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@id, @a, 'supercharger')", new { id = Guid.NewGuid(), a });
        (await Matches(conn, a, "supercharger")).Should().BeTrue();
        (await PendingJobs(conn)).Should().Be(0);

        // Down: inline -> queued restores the enqueue trigger.
        await ApplyAsync(queuedCtx, inline, queued);
        (await Triggers(conn)).Should().Equal("ij_products__ij_versions_ct_t");
        await conn.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@id, @a, 'piston')", new { id = Guid.NewGuid(), a });
        (await PendingJobs(conn)).Should().BeGreaterThan(0);
        (await Matches(conn, a, "piston")).Should().BeFalse();

        // Up again then remove the entity entirely: no ij_ Ferret objects survive.
        await ApplyAsync(inlineCtx, queued, inline);
        await ApplyAsync(inlineCtx, inline, null);
        (await conn.QuerySingleAsync<int>("SELECT count(*) FROM pg_trigger WHERE tgname LIKE 'ij\\_%'")).Should().Be(0);
        (await conn.QuerySingleAsync<int>("SELECT count(*) FROM pg_proc WHERE proname LIKE 'ij\\_%'")).Should().Be(0);
    }

    [Fact]
    public async Task Queued_join_text_survives_an_owner_edit_without_a_worker()
    {
        await using var conn = await ResetAsync();
        await using var ctx = Context<IjQueuedProduct>();

        // The migration's inline backfill indexes the existing child: the state a drained queue leaves.
        var a = Guid.NewGuid();
        await conn.ExecuteAsync("INSERT INTO ij_products (id, name) VALUES (@a, 'alpha')", new { a });
        await conn.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@id, @a, 'turbocharger')", new { id = Guid.NewGuid(), a });
        await ApplyAsync(ctx, null, Model(ctx));
        (await Matches(conn, a, "turbocharger")).Should().BeTrue();

        // Owner-local edit recomputes the joined text instead of wiping it.
        await conn.ExecuteAsync("UPDATE ij_products SET name = 'gamma' WHERE id = @a", new { a });
        (await Matches(conn, a, "gamma")).Should().BeTrue();
        (await Matches(conn, a, "turbocharger")).Should().BeTrue();
        (await PendingJobs(conn)).Should().Be(0);

        // Child writes still go through the queue.
        await conn.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@id, @a, 'supercharger')", new { id = Guid.NewGuid(), a });
        (await PendingJobs(conn)).Should().BeGreaterThan(0);
        (await Matches(conn, a, "supercharger")).Should().BeFalse();

        // An owner INSERT is composed from its children too (none yet) and stays searchable by name.
        var b = Guid.NewGuid();
        await conn.ExecuteAsync("INSERT INTO ij_products (id, name) VALUES (@b, 'beta')", new { b });
        (await Matches(conn, b, "beta")).Should().BeTrue();
    }

    [Fact]
    public async Task Upgrading_a_queued_entity_recreates_the_owner_trigger_that_wiped_joined_text()
    {
        await using var conn = await ResetAsync();
        await using var legacyCtx = new IjLegacyQueuedContext(
            new DbContextOptionsBuilder<IjLegacyQueuedContext>().UseNpgsql(fx.ConnectionString).EnableServiceProviderCaching(false).Options);
        await using var ctx = Context<IjQueuedProduct>();
        var legacy = Model(legacyCtx);
        var current = Model(ctx);

        var a = Guid.NewGuid();
        await conn.ExecuteAsync("INSERT INTO ij_products (id, name) VALUES (@a, 'alpha')", new { a });
        await conn.ExecuteAsync(
            "INSERT INTO ij_versions (id, product_id, description) VALUES (@id, @a, 'turbocharger')", new { id = Guid.NewGuid(), a });
        await ApplyAsync(legacyCtx, null, legacy);
        // The owner sync function an older Ferret generated: owner columns only.
        await conn.ExecuteAsync("""
            CREATE OR REPLACE FUNCTION "ij_products_search_sync"() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO "ij_products_search" ("id", "content_tsv", "updated_at")
                VALUES (NEW."id", setweight(to_tsvector('simple', coalesce(NEW."name", '')), 'A'), now())
                ON CONFLICT ("id") DO UPDATE SET "content_tsv" = EXCLUDED."content_tsv", "updated_at" = now();
                RETURN NEW;
            END;
            $$;
            """);
        await conn.ExecuteAsync("UPDATE ij_products SET name = 'gamma' WHERE id = @a", new { a });
        (await Matches(conn, a, "turbocharger")).Should().BeFalse();

        // The upgrade migration: one statement, the owner trigger re-created; no backfill.
        var up = MigrationApply.Differ(ctx).GetDifferences(legacy, current).OfType<SqlOperation>().ToList();
        up.Should().ContainSingle().Which.Sql.Should().StartWith("CREATE OR REPLACE FUNCTION \"ij_products_search_sync\"()");
        await MigrationApply.ApplyAsync(ctx, up, current.Model);
        (await Matches(conn, a, "turbocharger")).Should().BeFalse();

        await conn.ExecuteAsync("UPDATE ij_products SET name = 'delta' WHERE id = @a", new { a });
        (await Matches(conn, a, "delta")).Should().BeTrue();
        (await Matches(conn, a, "turbocharger")).Should().BeTrue();

        // Once the snapshot carries the revision, the next migration is empty again.
        MigrationApply.Differ(ctx).GetDifferences(current, current).OfType<SqlOperation>().Should().BeEmpty();
    }

    [Fact]
    public async Task Inline_many_to_one_refreshes_owners_on_owner_and_lookup_writes()
    {
        await using var conn = await ResetCategoriesAsync();
        await using var ctx = CatContext();
        var model = Model(ctx);
        await ApplyAsync(ctx, null, model);
        MigrationApply.Differ(ctx).GetDifferences(model, Model(ctx)).Should().BeEmpty();

        var (c1, c2, p1, p2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await conn.ExecuteAsync(
            "INSERT INTO ij_categories (id, name) VALUES (@c1, 'brakes'), (@c2, 'exhaust')", new { c1, c2 });

        // INSERT of the owner picks up the referenced row.
        await conn.ExecuteAsync(
            "INSERT INTO ij_cat_products (id, name, category_id) VALUES (@p1, 'caliper', @c1), (@p2, 'rotor', @c1)",
            new { p1, p2, c1 });
        (await CatMatches(conn, p1, "brakes")).Should().BeTrue();
        (await CatMatches(conn, p1, "caliper")).Should().BeTrue();

        // Owner-local edit keeps the joined text.
        await conn.ExecuteAsync("UPDATE ij_cat_products SET name = 'pad' WHERE id = @p1", new { p1 });
        (await CatMatches(conn, p1, "pad")).Should().BeTrue();
        (await CatMatches(conn, p1, "brakes")).Should().BeTrue();

        // Lookup-row update refreshes every referencing owner.
        await conn.ExecuteAsync("UPDATE ij_categories SET name = 'stopping' WHERE id = @c1", new { c1 });
        (await CatMatches(conn, p1, "stopping")).Should().BeTrue();
        (await CatMatches(conn, p2, "stopping")).Should().BeTrue();
        (await CatMatches(conn, p2, "brakes")).Should().BeFalse();

        // FK move: the owner now carries the new row's text.
        await conn.ExecuteAsync("UPDATE ij_cat_products SET category_id = @c2 WHERE id = @p2", new { p2, c2 });
        (await CatMatches(conn, p2, "exhaust")).Should().BeTrue();
        (await CatMatches(conn, p2, "stopping")).Should().BeFalse();

        (await conn.QuerySingleAsync<long>(
            "SELECT count(*) FROM ferret_reindex_jobs WHERE entity = 'public.ij_cat_products'")).Should().Be(0);
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("move")]
    public async Task Owner_write_racing_a_lookup_update_reads_the_committed_lookup_text(string write)
    {
        await using var conn = await ResetCategoriesAsync();
        await using var ctx = CatContext();
        await ApplyAsync(ctx, null, Model(ctx));
        var (c1, c2, p) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await conn.ExecuteAsync(
            "INSERT INTO ij_categories (id, name) VALUES (@c1, 'brakes'), (@c2, 'exhaust')", new { c1, c2 });
        if (write == "move")
            await conn.ExecuteAsync(
                "INSERT INTO ij_cat_products (id, name, category_id) VALUES (@p, 'caliper', @c2)", new { p, c2 });

        await using var t1Conn = new NpgsqlConnection(fx.ConnectionString);
        await using var t2Conn = new NpgsqlConnection(fx.ConnectionString);
        await t1Conn.OpenAsync();
        await t2Conn.OpenAsync();
        await using var t1 = await t1Conn.BeginTransactionAsync();
        await using var t2 = await t2Conn.BeginTransactionAsync();

        // T1's lookup trigger cannot see T2's uncommitted owner; T2 must wait for T1 instead
        // of reading the old name (its FK check's KEY SHARE does not conflict with T1).
        await t1Conn.ExecuteAsync("UPDATE ij_categories SET name = 'stopping' WHERE id = @c1", new { c1 }, t1);
        var second = write == "insert"
            ? t2Conn.ExecuteAsync(
                "INSERT INTO ij_cat_products (id, name, category_id) VALUES (@p, 'caliper', @c1)", new { p, c1 }, t2)
            : t2Conn.ExecuteAsync("UPDATE ij_cat_products SET category_id = @c1 WHERE id = @p", new { p, c1 }, t2);
        await Task.Delay(500);
        await t1.CommitAsync();
        await second;
        await t2.CommitAsync();

        (await CatMatches(conn, p, "stopping")).Should().BeTrue();
        (await CatMatches(conn, p, "brakes")).Should().BeFalse();
    }

    private IjDbContext<T> Context<T>() where T : class =>
        new(new DbContextOptionsBuilder<IjDbContext<T>>()
            .UseNpgsql(fx.ConnectionString).EnableServiceProviderCaching(false).Options);

    private static IRelationalModel Model(DbContext ctx) =>
        ctx.GetService<IDesignTimeModel>().Model.GetRelationalModel();

    // Ferret's ops only (they render to SqlOperation): the source tables are created by hand.
    private static async Task ApplyAsync(DbContext ctx, IRelationalModel? source, IRelationalModel? target) =>
        await MigrationApply.ApplyAsync(
            ctx, MigrationApply.Differ(ctx).GetDifferences(source, target).OfType<SqlOperation>().ToList(), target?.Model);

    private async Task<NpgsqlConnection> ResetAsync()
    {
        var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(@"
            DROP TABLE IF EXISTS ij_products_search, ij_versions, ij_products CASCADE;
            DROP FUNCTION IF EXISTS ij_products_search_sync() CASCADE;
            DROP FUNCTION IF EXISTS ij_products__ij_versions_ct() CASCADE;
            " + FullTextDdlBuilder.EnsureReindexJobsTable("public") + @"
            DELETE FROM ferret_reindex_jobs WHERE entity = 'public.ij_products';
            CREATE TABLE ij_products (id uuid PRIMARY KEY, name text NOT NULL);
            CREATE TABLE ij_versions (
                id uuid PRIMARY KEY,
                product_id uuid REFERENCES ij_products(id) ON DELETE CASCADE,
                description text NOT NULL
            );");
        return conn;
    }

    private IjCatDbContext CatContext() =>
        new(new DbContextOptionsBuilder<IjCatDbContext>()
            .UseNpgsql(fx.ConnectionString).EnableServiceProviderCaching(false).Options);

    private async Task<NpgsqlConnection> ResetCategoriesAsync()
    {
        var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(@"
            DROP TABLE IF EXISTS ij_cat_products_search, ij_cat_products, ij_categories CASCADE;
            DROP FUNCTION IF EXISTS ij_cat_products_search_sync() CASCADE;
            DROP FUNCTION IF EXISTS ij_cat_products__ij_categories_ct() CASCADE;
            " + FullTextDdlBuilder.EnsureReindexJobsTable("public") + @"
            DELETE FROM ferret_reindex_jobs WHERE entity = 'public.ij_cat_products';
            CREATE TABLE ij_categories (id uuid PRIMARY KEY, name text NOT NULL);
            CREATE TABLE ij_cat_products (
                id uuid PRIMARY KEY,
                name text NOT NULL,
                category_id uuid REFERENCES ij_categories(id)
            );");
        return conn;
    }

    private static Task<bool> CatMatches(NpgsqlConnection conn, Guid id, string term) =>
        conn.QuerySingleAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM ij_cat_products_search WHERE id = @id AND content_tsv @@ plainto_tsquery('simple', @term))",
            new { id, term });

    private static Task<bool> Matches(NpgsqlConnection conn, Guid id, string term, NpgsqlTransaction? tx = null) =>
        conn.QuerySingleAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM ij_products_search WHERE id = @id AND content_tsv @@ plainto_tsquery('simple', @term))",
            new { id, term }, tx);

    private static Task<long> PendingJobs(NpgsqlConnection conn) =>
        conn.QuerySingleAsync<long>(
            "SELECT count(*) FROM ferret_reindex_jobs WHERE entity = @Entity AND status = 'pending'",
            new { Entity });

    private static async Task<List<string>> Triggers(NpgsqlConnection conn) =>
        (await conn.QueryAsync<string>(
            "SELECT tgname FROM pg_trigger WHERE tgrelid = 'ij_versions'::regclass AND NOT tgisinternal ORDER BY tgname"))
        .ToList();
}
