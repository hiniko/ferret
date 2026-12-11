using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Engine.Reindex;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Reindex;

/// <summary>Reindex jobs are keyed by <c>schema.table</c>; pre-0.3.0 bare table names still resolve when unambiguous.</summary>
[Collection("postgres")]
public class ReindexIdentityTests
{
    private readonly PostgresFixture _fx;

    public ReindexIdentityTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "idn_legacy")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class IdnLegacy : ISearchableEntity<long>
    {
        public long Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Name { get; init; } = "";
    }

    [SearchableEntity(Table = "dup_campaigns")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class DupPublic : ISearchableEntity<long>
    {
        public long Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Name { get; init; } = "";
    }

    [SearchableEntity(Schema = "dup", Table = "dup_campaigns")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class DupOther : ISearchableEntity<long>
    {
        public long Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Name { get; init; } = "";
    }

    // Registry (attribute-only) says public.idn_efonly; the table's real schema lives only in EF config.
    [SearchableEntity(Table = "idn_efonly")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class IdnEfOnly : ISearchableEntity<long>
    {
        public long Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Name { get; init; } = "";
    }

    [Fact]
    public async Task Drain_resolves_job_qualified_by_ef_only_schema()
    {
        // Migrations and triggers enqueue idn_app.idn_efonly (EF schema); the runtime registry says
        // public.idn_efonly. The table part matches exactly one registered model, so the job drains.
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            DROP SCHEMA IF EXISTS idn_app CASCADE;
            CREATE SCHEMA idn_app;
            CREATE TABLE idn_app.idn_efonly (id bigint PRIMARY KEY, name text NOT NULL);
            INSERT INTO idn_app.idn_efonly VALUES (1, 'alpha'), (2, 'beta');
            {FullTextDdlBuilder.CreateSidecarTable("idn_efonly_search", "idn_app", "idn_efonly", "idn_app", "id", "bigint")}
            {FullTextDdlBuilder.AddGroupColumn("idn_efonly_search", "idn_app", "content_tsv")}
            {FullTextDdlBuilder.EnsureReindexJobsTable("public")}
            TRUNCATE TABLE "public"."ferret_reindex_jobs" RESTART IDENTITY;
            {FullTextDdlBuilder.EnqueueReindexJob("public", ReindexJobIdentity.For("idn_app", "idn_efonly"), "content", 100)}
            """);

        // The registry's null schema means unqualified names; the app reaches the table via search_path.
        (await Drain(searchPath: "idn_app,public")).Should().Be(1);

        (await conn.ExecuteScalarAsync<string>("SELECT status FROM ferret_reindex_jobs ORDER BY id DESC LIMIT 1"))
            .Should().Be("done");
        (await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM idn_app.idn_efonly_search WHERE content_tsv IS NOT NULL")).Should().Be(2);
    }

    [Fact]
    public async Task Qualified_job_matching_two_registered_tables_by_name_is_ambiguous()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            {FullTextDdlBuilder.EnsureReindexJobsTable("public")}
            TRUNCATE TABLE "public"."ferret_reindex_jobs" RESTART IDENTITY;
            {FullTextDdlBuilder.EnqueueReindexJob("public", "elsewhere.dup_campaigns", "content", 100)}
            """);

        (await Drain()).Should().Be(0);

        var error = await conn.ExecuteScalarAsync<string>(
            "SELECT error FROM ferret_reindex_jobs WHERE entity = 'elsewhere.dup_campaigns' ORDER BY id DESC LIMIT 1");
        error.Should().Contain("ambiguous").And.Contain("public.dup_campaigns").And.Contain("dup.dup_campaigns");
    }

    [Fact]
    public async Task Drain_resolves_legacy_bare_table_job()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS idn_legacy_search CASCADE;
            DROP TABLE IF EXISTS idn_legacy CASCADE;
            CREATE TABLE idn_legacy (id bigint PRIMARY KEY, name text NOT NULL);
            INSERT INTO idn_legacy VALUES (1, 'alpha'), (2, 'beta');
            {FullTextDdlBuilder.CreateSidecarTable("idn_legacy_search", null, "idn_legacy", null, "id", "bigint")}
            {FullTextDdlBuilder.AddGroupColumn("idn_legacy_search", null, "content_tsv")}
            {FullTextDdlBuilder.EnsureReindexJobsTable("public")}
            TRUNCATE TABLE "public"."ferret_reindex_jobs" RESTART IDENTITY;
            {FullTextDdlBuilder.EnqueueReindexJob("public", "idn_legacy", "content", 100)}
            """);

        (await Drain()).Should().Be(1);

        (await conn.ExecuteScalarAsync<string>("SELECT status FROM ferret_reindex_jobs ORDER BY id DESC LIMIT 1"))
            .Should().Be("done");
        (await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM idn_legacy_search WHERE content_tsv IS NOT NULL")).Should().Be(2);
    }

    [Fact]
    public async Task Same_table_in_two_schemas_does_not_collide()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();

        var ft = new FullTextOptions();
        var sidecar = FullTextSidecarNaming.TableName("dup_campaigns", ft);
        var fn = FullTextSidecarNaming.SyncFunctionName("dup_campaigns");
        var trg = FullTextSidecarNaming.SyncTriggerName("dup_campaigns");
        var groups = new[]
        {
            new FullTextGroup
            {
                Name = "content", FullTextConfig = "simple", Reindex = ReindexMode.Concurrent,
                Properties = [new FullTextGroupProperty { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A }],
            },
        };

        var ddl = new List<string>
        {
            "DROP SCHEMA IF EXISTS dup CASCADE;",
            "DROP TABLE IF EXISTS public.dup_campaigns CASCADE;",
            "DROP FUNCTION IF EXISTS public.dup_campaigns_search_sync();",
            "CREATE SCHEMA dup;",
            "CREATE TABLE public.dup_campaigns (id bigint PRIMARY KEY, name text NOT NULL);",
            "CREATE TABLE dup.dup_campaigns (id bigint PRIMARY KEY, name text NOT NULL);",
            "INSERT INTO public.dup_campaigns VALUES (1, 'pub one'), (2, 'pub two');",
            "INSERT INTO dup.dup_campaigns VALUES (10, 'dup one'), (11, 'dup two'), (12, 'dup three');",
        };
        foreach (var schema in new string?[] { null, "dup" })
        {
            ddl.Add(FullTextDdlBuilder.CreateSidecarTable(sidecar, schema, "dup_campaigns", schema, "id", "bigint"));
            ddl.Add(FullTextDdlBuilder.AddGroupColumn(sidecar, schema, "content_tsv"));
            ddl.Add(FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
                sidecar, schema, "dup_campaigns", schema, "id", fn, trg, "_tsv", groups));
        }
        ddl.Add(FullTextDdlBuilder.EnsureReindexJobsTable("public"));
        ddl.Add("TRUNCATE TABLE \"public\".\"ferret_reindex_jobs\" RESTART IDENTITY;");
        ddl.Add(FullTextDdlBuilder.EnqueueReindexJob("public", ReindexJobIdentity.For(null, "dup_campaigns"), "content", 100));
        ddl.Add(FullTextDdlBuilder.EnqueueReindexJob("public", ReindexJobIdentity.For("dup", "dup_campaigns"), "content", 100));
        await conn.ExecuteAsync(string.Join("\n", ddl));

        (await Drain()).Should().Be(2);

        (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM public.dup_campaigns_search")).Should().Be(2);
        (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM dup.dup_campaigns_search")).Should().Be(3);
        (await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace " +
            "WHERE proname = 'dup_campaigns_search_sync'")).Should().Be(2);

        // A bare name is ambiguous across the two schemas and must fail loudly, naming both candidates.
        await conn.ExecuteAsync(FullTextDdlBuilder.EnqueueReindexJob("public", "dup_campaigns", "content", 100));
        (await Drain()).Should().Be(0);
        var error = await conn.ExecuteScalarAsync<string>(
            "SELECT error FROM ferret_reindex_jobs WHERE entity = 'dup_campaigns' ORDER BY id DESC LIMIT 1");
        error.Should().Contain("public.dup_campaigns").And.Contain("dup.dup_campaigns");
    }

    private async Task<int> Drain(string? searchPath = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(opts => opts
            .ScanAssembly(typeof(ReindexIdentityTests).Assembly)
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple"));
        await using var sp = sc.BuildServiceProvider();

        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true, SearchPath = searchPath };
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return await sp.GetRequiredService<IReindexRunner>().DrainAsync(session, CancellationToken.None);
    }
}
