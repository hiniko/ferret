using System.Data.Common;
using Ferret.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferret.Core.Tests.Engine;

/// <summary>Kind + Parameter at real engine throw sites, and the <see cref="IFerretFaultHandler"/> boundary.</summary>
public sealed class FerretFaultTests
{
    [SearchableEntity]
    public sealed class Doc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Title { get; init; } = "";
        [Filterable] public string Status { get; init; } = "";
    }

    private sealed class Session : IFerretSession
    {
        public ISqlDialect Dialect { get; } = new PostgresDialect();
        public IEntityHydrator Hydrator => throw new NotSupportedException();
        public Task<DbConnection> OpenConnectionAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("OPEN_CONNECTION_REACHED");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Handler(Func<FerretFault, Exception?> handle) : IFerretFaultHandler
    {
        public List<FerretFault> Seen { get; } = [];
        public Exception? Handle(FerretFault fault)
        {
            Seen.Add(fault);
            return handle(fault);
        }
    }

    private sealed class Replaced(FerretFault fault) : Exception(fault.Message)
    {
        public FerretFault Fault { get; } = fault;
    }

    private static FerretEngine Engine(IFerretFaultHandler? handler = null) =>
        new(EntityRegistry.Build([typeof(Doc)], new SnakeCaseNamingStrategy()), [],
            new FerretRuntimeOptions(), new BaseFilterResolver([], new BaseFilterOptions()), faultHandler: handler);

    private static async Task<FerretQueryException> Offset(PagedQuery<Doc, Guid> query, IFerretFaultHandler? handler = null)
        => (await FluentActions.Awaiting(() => Engine(handler).SearchOffsetAsync(new Session(), query))
            .Should().ThrowAsync<FerretQueryException>()).Which;

    private static PagedQuery<Doc, Guid> Q => new() { Mode = PaginationMode.Offset };

    [Fact]
    public async Task Limit_out_of_range()
    {
        var ex = await Offset(Q with { Limit = 0 });
        (ex.Parameter, ex.Kind, ex.Fault.Value).Should().Be(("limit", FerretFaultKind.OutOfRange, "0"));
    }

    [Fact]
    public async Task Page_out_of_range()
    {
        var ex = await Offset(Q with { Page = 0 });
        (ex.Parameter, ex.Kind, ex.Fault.Field).Should().Be(("page", FerretFaultKind.OutOfRange, null));
        ex.Message.Should().Be("page: must be at least 1");
    }

    [Fact]
    public async Task Search_field_not_searchable()
    {
        var ex = await Offset(Q with { Search = "x", SearchFields = ["Status"] });
        (ex.Parameter, ex.Kind, ex.Field).Should().Be(("fields", FerretFaultKind.NotSearchable, "Status"));
    }

    [Fact]
    public async Task Filter_not_filterable_reports_the_wire_spelling()
    {
        var ex = await Offset(Q with
        {
            Filter = [Filters.Eq("Title", "x")],
            WireFieldName = p => p == "Title" ? "title" : p,
        });

        (ex.Parameter, ex.Kind, ex.Field, ex.PropertyName).Should().Be(("filter", FerretFaultKind.NotFilterable, "title", "Title"));
        ex.Message.Should().Be("title: not filterable");
    }

    [Fact]
    public async Task Cursor_search_reports_the_cursor_parameter()
    {
        var query = new PagedQuery<Doc, Guid>
        {
            Mode = PaginationMode.Cursor, Search = "x", Cursor = "!!", CursorDirection = CursorDirection.Backward,
        };
        var ex = (await FluentActions.Awaiting(() => Engine().SearchCursorAsync(new Session(), query))
            .Should().ThrowAsync<InvalidCursorException>()).Which;
        (ex.Parameter, ex.Kind).Should().Be(("before", FerretFaultKind.InvalidCursor));
    }

    [Fact]
    public async Task Multi_search_blank_term_is_required()
    {
        var query = new MultiSearchQuery { Search = " ", Entities = [] };
        var ex = (await FluentActions.Awaiting(() => Engine().MultiSearchAsync(new Session(), query))
            .Should().ThrowAsync<FerretQueryException>()).Which;
        (ex.Parameter, ex.Kind).Should().Be(("q", FerretFaultKind.Required));
    }

    [Fact]
    public async Task Unknown_search_field_reports_the_raw_value_sent()
    {
        var ex = await Offset(Q with
        {
            Search = "x",
            SearchFields = ["fooBar"],
            WireFieldName = System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName,
        });
        (ex.Parameter, ex.Field, ex.PropertyName).Should().Be(("fields", "fooBar", null));
    }

    [Fact]
    public async Task Unsearchable_mapped_search_field_reports_its_wire_spelling()
    {
        var ex = await Offset(Q with
        {
            Search = "x",
            SearchFields = ["Status"],
            WireFieldName = System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName,
        });
        (ex.Parameter, ex.Field, ex.PropertyName).Should().Be(("fields", "status", "Status"));
    }

    [Fact]
    public async Task Multi_search_unknown_type_names_only_the_callers_value()
    {
        var table = EntityRegistry.Build([typeof(Doc)], new SnakeCaseNamingStrategy()).Get<Doc>().TableName;
        var query = new MultiSearchQuery
        {
            Search = "x",
            Types = ["nope"],
            Entities = [new MultiSearchEntityDefinition
            {
                EntityType = typeof(Doc),
                Projection = (System.Linq.Expressions.Expression<Func<Doc, string>>)(d => d.Title),
            }],
        };
        var ex = (await FluentActions.Awaiting(() => Engine().MultiSearchAsync(new Session(), query))
            .Should().ThrowAsync<FerretQueryException>()).Which;
        (ex.Parameter, ex.Kind, ex.Fault.Value).Should().Be(("types", FerretFaultKind.InvalidValue, "nope"));
        ex.Message.Should().Contain("nope").And.NotContain(table);
    }

    [Fact]
    public async Task Handler_replaces_the_exception()
    {
        var handler = new Handler(f => new Replaced(f));
        var act = () => Engine(handler).SearchOffsetAsync(new Session(), Q with
        {
            Filter = [Filters.Eq("Title", "x")],
            WireFieldName = p => p == "Title" ? "title" : p,
        });

        var replaced = (await act.Should().ThrowAsync<Replaced>()).Which;
        replaced.Fault.Should().Be(new FerretFault("filter", "title", FerretFaultKind.NotFilterable, null, "not filterable"));
        handler.Seen.Should().ContainSingle();
    }

    [Fact]
    public async Task Handler_returning_null_keeps_the_default()
    {
        var handler = new Handler(_ => null);
        var ex = await Offset(Q with { Limit = 0 }, handler);
        ex.Message.Should().Be("limit: must be between 1 and 2147483646");
        handler.Seen.Should().ContainSingle().Which.Kind.Should().Be(FerretFaultKind.OutOfRange);
    }

    [Fact]
    public async Task AddFerret_registers_the_handler_for_the_engine()
    {
        var services = new ServiceCollection();
        services.AddFerret(o => o.Faults.Use<ReplacingHandler>());
        await using var sp = services.BuildServiceProvider();

        var act = () => sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync(new Session(), Q with { Limit = 0 });

        await act.Should().ThrowAsync<Replaced>();
    }

    public sealed class ReplacingHandler : IFerretFaultHandler
    {
        public Exception? Handle(FerretFault fault) => new Replaced(fault);
    }
}
