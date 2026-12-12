using System.Data.Common;
using System.Globalization;
using Dapper;
using Ferret.Abstractions;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Embeddings;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Vector;

/// <summary>
/// Base filters (soft delete) apply on the vector and hybrid (trigram + vector) search paths.
/// Each table holds 3 rows, 1 soft-deleted, all matching "report".
/// </summary>
[Collection("pgvector")]
public class VectorBaseFilterTests
{
    private readonly PgVectorFixture _fx;

    public VectorBaseFilterTests(PgVectorFixture fx) => _fx = fx;

    [SearchableEntity(Table = "vbf_vdocs")]
    [BaseFilter("SoftDelete", nameof(DeletedAt), FilterOperator.IsNull)]
    public sealed class VbfVectorDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
        public DateTimeOffset? DeletedAt { get; init; }
    }

    // Hybrid: trigram (Title) + vector (Body).
    [SearchableEntity(Table = "vbf_hdocs")]
    [BaseFilter("SoftDelete", nameof(DeletedAt), FilterOperator.IsNull)]
    public sealed class VbfHybridDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
        public DateTimeOffset? DeletedAt { get; init; }
    }

    [SkippableFact]
    public async Task Vector_search_hides_soft_deleted()
    {
        var deleted = await SeedAsync("vbf_vdocs", hybrid: false);
        await using var sp = Services<VbfVectorDoc>();

        var r = await SearchAsync<VbfVectorDoc>(sp);

        r.Items.Should().HaveCount(2).And.OnlyContain(d => d.DeletedAt == null);
        r.Items.Select(d => d.Id).Should().NotContain(deleted);
    }

    [SkippableFact]
    public async Task Hybrid_search_hides_soft_deleted()
    {
        var deleted = await SeedAsync("vbf_hdocs", hybrid: true);
        await using var sp = Services<VbfHybridDoc>();

        var r = await SearchAsync<VbfHybridDoc>(sp);

        r.Items.Should().HaveCount(2).And.OnlyContain(d => d.DeletedAt == null);
        r.Items.Select(d => d.Id).Should().NotContain(deleted);
    }

    private async Task<OffsetResult<T>> SearchAsync<T>(ServiceProvider sp) where T : class
    {
        await using var session = new DapperSession(
            _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<T, Guid>(session,
            new PagedQuery<T, Guid> { Mode = PaginationMode.Offset, Search = "report", Limit = 10 });
    }

    internal static ServiceProvider Services<T>() where T : class
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(T).Assembly)
            .UseTrigramSearch()
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple")
            .UseVectorSearch(v => v.UseEmbeddingProvider(_ => new FakeEmbeddingProvider(8)))
            .UseHybridSearch(_ => { }));
        return sc.BuildServiceProvider();
    }

    /// <summary>3 rows ("alpha report 1..3"), the last soft-deleted; returns the deleted id.</summary>
    private async Task<Guid> SeedAsync(string table, bool hybrid)
    {
        var deleted = Guid.NewGuid();
        await SeedRowsAsync(_fx.ConnectionString, table, hybrid,
            [(Guid.NewGuid(), "alpha report 1", false), (Guid.NewGuid(), "alpha report 2", false), (deleted, "alpha report 3", true)]);
        return deleted;
    }

    /// <summary>
    /// Creates <paramref name="table"/> (id, title, body, deleted_at) with its vector sidecar and one
    /// embedding per row, derived from that row's own body so every row has a distinct vector.
    /// </summary>
    internal static async Task SeedRowsAsync(
        string connectionString, string table, bool hybrid, IReadOnlyList<(Guid Id, string Text, bool Deleted)> rows)
    {
        var vo = new VectorOptions();
        var provider = new FakeEmbeddingProvider(8);
        var side = VectorSidecarNaming.TableName(table, vo);
        var vcol = VectorSidecarNaming.ColumnName("content", vo, VectorSidecarNaming.CurrentVersion);

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            DROP TABLE IF EXISTS "{side}" CASCADE;
            DROP TABLE IF EXISTS {table} CASCADE;
            CREATE TABLE {table} (id uuid PRIMARY KEY, title text NOT NULL DEFAULT '', body text NOT NULL, deleted_at timestamptz NULL);
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(side, null, table, null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(side, null, vcol, provider.Dimensions)}
            DELETE FROM ferret_vector_versions WHERE entity = 'public.{table}';
            INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status)
            VALUES ('public.{table}', 'content', '{provider.ModelId}', {provider.Dimensions}, '{vcol}', 'active');
            """);
        foreach (var (id, text, isDeleted) in rows)
        {
            await conn.ExecuteAsync(
                $"INSERT INTO {table} (id, title, body, deleted_at) VALUES (@id, @title, @text, @del)",
                new { id, title = hybrid ? text : "", text, del = isDeleted ? DateTimeOffset.UtcNow : (DateTimeOffset?)null });
            var vec = await provider.EmbedAsync(text, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            await conn.ExecuteAsync($"INSERT INTO \"{side}\" (id, \"{vcol}\") VALUES (@id, @vec::vector)", new { id, vec = lit });
        }
    }
}
