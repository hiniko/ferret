using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Models;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>#34: an offset-less DateTime filter value binds as UTC, so Npgsql accepts it for timestamptz.</summary>
[Collection("postgres")]
public class OffsetlessTimestampFilterTests
{
    private readonly PostgresFixture _fx;

    public OffsetlessTimestampFilterTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "ts_filter_docs")]
    public sealed class TsDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable, Sortable] public DateTime Stamp { get; init; }
    }

    [Theory]
    [InlineData("2026-03-01T12:00:00")]
    [InlineData("2026-03-01T14:00:00+02:00")]
    public async Task Offsetless_and_offset_values_filter_a_timestamptz_column(string value)
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            DROP TABLE IF EXISTS ts_filter_docs;
            CREATE TABLE ts_filter_docs (id uuid PRIMARY KEY, stamp timestamptz NOT NULL);
            INSERT INTO ts_filter_docs VALUES (gen_random_uuid(), '2026-03-01T11:00:00Z'), (gen_random_uuid(), '2026-03-01T13:00:00Z');
            """);

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(TsDoc).Assembly).UseTrigramSearch());
        var sp = sc.BuildServiceProvider();
        var session = new DapperSession(
            _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());

        var r = await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<TsDoc, Guid>(session,
            new PagedQuery<TsDoc, Guid>
            {
                Mode = PaginationMode.Offset,
                Limit = 10,
                Filter = [new FilterClause { Field = nameof(TsDoc.Stamp), Operator = FilterOperator.GreaterThanOrEqual, Value = value }],
            });

        r.Items.Should().ContainSingle().Which.Stamp.Should().Be(new DateTime(2026, 3, 1, 13, 0, 0, DateTimeKind.Utc));
    }
}
