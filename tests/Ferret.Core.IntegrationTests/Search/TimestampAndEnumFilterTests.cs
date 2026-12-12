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

/// <summary>
/// #34: DateTime filter values work against both <c>timestamptz</c> and <c>timestamp</c> columns
/// (offset-less values read as UTC). #49: <c>in</c> on a native Postgres enum column binds labels like <c>eq</c>.
/// </summary>
[Collection("postgres")]
public class TimestampAndEnumFilterTests
{
    private readonly PostgresFixture _fx;

    public TimestampAndEnumFilterTests(PostgresFixture fx) => _fx = fx;

    public enum State { Draft, Live, Archive }

    [SearchableEntity(Table = "ts_tz_docs")]
    public sealed class TzDoc : ISearchableEntity<Guid>
    {
        [Sortable] public Guid Id { get; init; }
        [Filterable, Sortable] public DateTime Stamp { get; init; }
        [Filterable] public DateTime? Maybe { get; init; }
    }

    [SearchableEntity(Table = "ts_plain_docs")]
    public sealed class PlainDoc : ISearchableEntity<Guid>
    {
        [Sortable] public Guid Id { get; init; }
        [Filterable, Sortable] public DateTime Stamp { get; init; }
        [Filterable] public DateTime? Maybe { get; init; }
    }

    [SearchableEntity(Table = "ts_enum_docs")]
    public sealed class EnumDoc : ISearchableEntity<Guid>
    {
        [Sortable] public Guid Id { get; init; }
        [Filterable, Sortable] public State State { get; init; }
    }

    private static readonly Guid[] Ids = [.. Enumerable.Range(1, 3).Select(i => Guid.Parse($"00000000-0000-0000-0000-00000000000{i}"))];

    private async Task<(IFerretEngine Engine, DapperSession Session)> SetupAsync(string? sessionTimeZone = null)
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("""
                DROP TABLE IF EXISTS ts_tz_docs, ts_plain_docs, ts_enum_docs;
                DROP TYPE IF EXISTS ts_state;
                CREATE TYPE ts_state AS ENUM ('Draft', 'Live', 'Archive');
                CREATE TABLE ts_tz_docs (id uuid PRIMARY KEY, stamp timestamptz NOT NULL, maybe timestamptz NULL);
                CREATE TABLE ts_plain_docs (id uuid PRIMARY KEY, stamp timestamp NOT NULL, maybe timestamp NULL);
                CREATE TABLE ts_enum_docs (id uuid PRIMARY KEY, state ts_state NOT NULL);
                INSERT INTO ts_tz_docs VALUES
                    ('00000000-0000-0000-0000-000000000001', '2026-03-01T11:00:00Z', '2026-03-01T11:00:00Z'),
                    ('00000000-0000-0000-0000-000000000002', '2026-03-01T13:00:00Z', NULL),
                    ('00000000-0000-0000-0000-000000000003', '2026-03-01T15:00:00Z', '2026-03-01T15:00:00Z');
                INSERT INTO ts_plain_docs VALUES
                    ('00000000-0000-0000-0000-000000000001', '2026-03-01 11:00:00', '2026-03-01 11:00:00'),
                    ('00000000-0000-0000-0000-000000000002', '2026-03-01 13:00:00', NULL),
                    ('00000000-0000-0000-0000-000000000003', '2026-03-01 15:00:00', '2026-03-01 15:00:00');
                INSERT INTO ts_enum_docs VALUES
                    ('00000000-0000-0000-0000-000000000001', 'Draft'),
                    ('00000000-0000-0000-0000-000000000002', 'Live'),
                    ('00000000-0000-0000-0000-000000000003', 'Archive');
                """);
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(TzDoc).Assembly).UseTrigramSearch());
        var sp = sc.BuildServiceProvider();
        // A mapped enum, as an app on a native Postgres enum column would register it.
        var dsb = new NpgsqlDataSourceBuilder(sessionTimeZone is null ? _fx.ConnectionString : $"{_fx.ConnectionString};Options=-c TimeZone={sessionTimeZone}");
        dsb.MapEnum<State>("ts_state", new Npgsql.NameTranslation.NpgsqlNullNameTranslator());
        var dataSource = dsb.Build();
        var session = new DapperSession(
            async ct => await dataSource.OpenConnectionAsync(ct),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }

    private static PagedQuery<T, Guid> Q<T>(string field, FilterOperator op, string value) where T : class => new()
    {
        Mode = PaginationMode.Offset,
        Limit = 10,
        Sort = [new SortClause { Field = "Id", Direction = SortDirection.Ascending }],
        Filter = [new FilterClause { Field = field, Operator = op, Value = value }],
    };

    // 13:00Z expressed three ways; every spelling means the same instant.
    public static TheoryData<string> Thirteen => new()
    {
        "2026-03-01T13:00:00", "2026-03-01T13:00:00Z", "2026-03-01T15:00:00+02:00",
    };

    [Theory, MemberData(nameof(Thirteen))]
    public async Task Timestamptz_eq_gte(string value)
    {
        var (engine, session) = await SetupAsync();
        await using var _ = session;
        (await engine.SearchOffsetAsync<TzDoc, Guid>(session, Q<TzDoc>("Stamp", FilterOperator.Equals, value)))
            .Items.Select(i => i.Id).Should().Equal(Ids[1]);
        (await engine.SearchOffsetAsync<TzDoc, Guid>(session, Q<TzDoc>("Stamp", FilterOperator.GreaterThanOrEqual, value)))
            .Items.Select(i => i.Id).Should().Equal(Ids[1], Ids[2]);
        (await engine.SearchOffsetAsync<TzDoc, Guid>(session, Q<TzDoc>("Maybe", FilterOperator.GreaterThan, value)))
            .Items.Select(i => i.Id).Should().Equal(Ids[2]);
    }

    [Theory, MemberData(nameof(Thirteen))]
    public async Task Timestamp_eq_gte(string value)
    {
        var (engine, session) = await SetupAsync();
        await using var _ = session;
        (await engine.SearchOffsetAsync<PlainDoc, Guid>(session, Q<PlainDoc>("Stamp", FilterOperator.Equals, value)))
            .Items.Select(i => i.Id).Should().Equal(Ids[1]);
        (await engine.SearchOffsetAsync<PlainDoc, Guid>(session, Q<PlainDoc>("Stamp", FilterOperator.GreaterThanOrEqual, value)))
            .Items.Select(i => i.Id).Should().Equal(Ids[1], Ids[2]);
        (await engine.SearchOffsetAsync<PlainDoc, Guid>(session, Q<PlainDoc>("Maybe", FilterOperator.GreaterThan, value)))
            .Items.Select(i => i.Id).Should().Equal(Ids[2]);
    }

    [Theory]
    [InlineData("Asia/Tokyo")]
    [InlineData("America/New_York")]
    public async Task Timestamp_column_is_compared_in_utc_whatever_the_session_time_zone(string zone)
    {
        var (engine, session) = await SetupAsync(zone);
        await using var _ = session;
        (await engine.SearchOffsetAsync<PlainDoc, Guid>(session, Q<PlainDoc>("Stamp", FilterOperator.Equals, "2026-03-01T15:00:00+02:00")))
            .Items.Select(i => i.Id).Should().Equal(Ids[1]);
        (await engine.SearchOffsetAsync<PlainDoc, Guid>(session, Q<PlainDoc>("Stamp", FilterOperator.In, "2026-03-01T13:00:00")))
            .Items.Select(i => i.Id).Should().Equal(Ids[1]);
        (await engine.SearchOffsetAsync<TzDoc, Guid>(session, Q<TzDoc>("Stamp", FilterOperator.Equals, "2026-03-01T13:00:00")))
            .Items.Select(i => i.Id).Should().Equal(Ids[1]);
    }

    [Fact]
    public async Task In_list_works_on_both_column_types()
    {
        var (engine, session) = await SetupAsync();
        await using var _ = session;
        const string list = "2026-03-01T11:00:00,2026-03-01T17:00:00+02:00";
        (await engine.SearchOffsetAsync<TzDoc, Guid>(session, Q<TzDoc>("Stamp", FilterOperator.In, list)))
            .Items.Select(i => i.Id).Should().Equal(Ids[0], Ids[2]);
        (await engine.SearchOffsetAsync<PlainDoc, Guid>(session, Q<PlainDoc>("Stamp", FilterOperator.In, list)))
            .Items.Select(i => i.Id).Should().Equal(Ids[0], Ids[2]);
    }

    [Fact]
    public async Task Unparsable_timestamp_is_a_query_fault()
    {
        var (engine, session) = await SetupAsync();
        await using var _ = session;
        var act = () => engine.SearchOffsetAsync<PlainDoc, Guid>(session, Q<PlainDoc>("Stamp", FilterOperator.Equals, "yesterday"));
        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("Stamp");
    }

    private static async Task<List<Guid>> WalkAsync<T>(IFerretEngine engine, IFerretSession session) where T : class
    {
        var seen = new List<Guid>();
        string? cursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var r = await engine.SearchCursorAsync<T, Guid>(session, new PagedQuery<T, Guid>
            {
                Mode = PaginationMode.Cursor,
                Limit = 1,
                Cursor = cursor,
                Sort = [new SortClause { Field = "Stamp", Direction = SortDirection.Descending }],
            });
            seen.AddRange(r.Items.Select(i => (Guid)typeof(T).GetProperty("Id")!.GetValue(i)!));
            if (!r.HasMore) break;
            cursor = r.NextCursor;
        }
        return seen;
    }

    [Fact]
    public async Task Cursor_walk_sorted_on_timestamp_and_timestamptz_columns()
    {
        var (engine, session) = await SetupAsync();
        await using var _ = session;
        (await WalkAsync<TzDoc>(engine, session)).Should().Equal(Ids[2], Ids[1], Ids[0]);
        (await WalkAsync<PlainDoc>(engine, session)).Should().Equal(Ids[2], Ids[1], Ids[0]);
    }

    [Fact]
    public async Task Native_enum_eq_and_in_bind_the_same_way()
    {
        var (engine, session) = await SetupAsync();
        await using var _ = session;
        (await engine.SearchOffsetAsync<EnumDoc, Guid>(session, Q<EnumDoc>("State", FilterOperator.Equals, "Live")))
            .Items.Select(i => i.Id).Should().Equal(Ids[1]);
        (await engine.SearchOffsetAsync<EnumDoc, Guid>(session, Q<EnumDoc>("State", FilterOperator.In, "Archive,Draft")))
            .Items.Select(i => i.Id).Should().Equal(Ids[0], Ids[2]);
    }

    [Fact]
    public async Task Cursor_walk_sorted_on_native_enum_round_trips_the_anchor_name()
    {
        var (engine, session) = await SetupAsync();
        await using var _ = session;
        var seen = new List<Guid>();
        string? cursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var r = await engine.SearchCursorAsync<EnumDoc, Guid>(session, new PagedQuery<EnumDoc, Guid>
            {
                Mode = PaginationMode.Cursor, Limit = 1, Cursor = cursor,
                Sort = [new SortClause { Field = "State", Direction = SortDirection.Ascending }],
            });
            seen.AddRange(r.Items.Select(i => i.Id));
            if (!r.HasMore) break;
            cursor = r.NextCursor;
        }
        seen.Should().Equal(Ids[0], Ids[1], Ids[2]);
    }

    [Fact]
    public async Task Native_enum_filter_rejects_a_number()
    {
        var (engine, session) = await SetupAsync();
        await using var _ = session;
        var act = () => engine.SearchOffsetAsync<EnumDoc, Guid>(session, Q<EnumDoc>("State", FilterOperator.Equals, "1"));
        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("State");
    }
}
