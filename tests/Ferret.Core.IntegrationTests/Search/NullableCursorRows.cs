using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Models;
using Ferret.Hydration.Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>
/// The <c>cursor_nullable</c> table shared by the browse and search halves of the nullable-sort traversal
/// matrix: its rows, the two placements as entities, and the unpaged reference order a walk must reproduce.
/// </summary>
internal static class NullableCursorRows
{
    [SearchableEntity(Table = "cursor_nullable")]
    public sealed class LastRow : ISearchableEntity<Guid>
    {
        [Sortable] public Guid Id { get; init; }
        [Sortable, Filterable] public int Grp { get; init; }
        [Sortable(Nulls = Nulls.Last)] public int? Due { get; init; }
        [Searchable] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "cursor_nullable")]
    public sealed class FirstRow : ISearchableEntity<Guid>
    {
        [Sortable] public Guid Id { get; init; }
        [Sortable, Filterable] public int Grp { get; init; }
        [Sortable(Nulls = Nulls.First)] public int? Due { get; init; }
        [Searchable] public string Body { get; init; } = "";
    }

    // Group 3 is all NULL; duplicate Dues force the tiebreak.
    public static readonly (int Seq, int Grp, int? Due)[] Rows =
    [
        (1, 1, 10), (2, 1, null), (3, 1, 20), (4, 1, 10), (5, 1, null), (6, 2, 30), (7, 2, null),
        (8, 2, 20), (9, 2, 30), (10, 3, null), (11, 3, null), (12, 1, 40), (13, 2, null), (14, 3, null),
    ];

    public static Guid IdOf(int seq) => Guid.Parse($"00000000-0000-0000-0000-{seq:D12}");

    public static IReadOnlyList<SortClause> ParseSort(string sort) =>
    [
        .. sort.Split(',').Select(s => new SortClause
        {
            Field = s[..^1],
            Direction = s[^1] == '-' ? SortDirection.Descending : SortDirection.Ascending,
        }),
    ];

    /// <summary>
    /// The ids in <c>ORDER BY</c> order for <paramref name="sort"/>, <c>due</c> placed by <paramref name="entity"/>'s
    /// declared Nulls, then <c>id <paramref name="idDirection"/></c> unless Id is already in the sort.
    /// </summary>
    public static async Task<List<Guid>> ReferenceOrder(
        string connectionString, string entity, string sort, string idDirection, string? where = null)
    {
        var nulls = entity == "Last" ? "NULLS LAST" : "NULLS FIRST";
        var clauses = ParseSort(sort);
        var order = clauses.Select(c =>
        {
            var col = c.Field.ToLowerInvariant();
            var dir = c.Direction == SortDirection.Descending ? "DESC" : "ASC";
            return col == "due" ? $"due {dir} {nulls}" : $"{col} {dir}";
        }).ToList();
        if (clauses.All(c => c.Field != "Id")) order.Add($"id {idDirection}");
        await using var conn = new NpgsqlConnection(connectionString);
        return [.. await conn.QueryAsync<Guid>(
            $"SELECT id FROM cursor_nullable {(where is null ? "" : $"WHERE {where} ")}ORDER BY {string.Join(", ", order)}")];
    }

    public static async Task<(IFerretEngine, DapperSession)> Setup(string connectionString)
    {
        await using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "CREATE TABLE IF NOT EXISTS cursor_nullable (id uuid primary key, grp int not null, due int null, body text not null)");
            await conn.ExecuteAsync("TRUNCATE cursor_nullable");
            await conn.ExecuteAsync(
                "INSERT INTO cursor_nullable (id, grp, due, body) VALUES (@Id, @Grp, @Due, 'deadline item')",
                Rows.Select(r => new { Id = IdOf(r.Seq), r.Grp, r.Due }));
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(LastRow).Assembly).UseTrigramSearch());
        var sp = sc.BuildServiceProvider();
        var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(connectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }
}
