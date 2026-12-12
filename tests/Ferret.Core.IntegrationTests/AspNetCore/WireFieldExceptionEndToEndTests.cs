using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore;
using Ferret.AspNetCore.DependencyInjection;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper.DependencyInjection;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.AspNetCore;

/// <summary>
/// Issue #33: an app that catches <see cref="FerretQueryException"/> itself sees the wire name in
/// <c>Field</c> (what the caller sent) and the CLR name in <c>PropertyName</c>, on MVC and minimal APIs.
/// </summary>
[Trait("Category", "Integration")]
[Collection("postgres")]
public sealed class WireFieldExceptionEndToEndTests
{
    private readonly PostgresFixture _fx;

    public WireFieldExceptionEndToEndTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "wf_books")]
    public sealed class WfBook : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable, Filterable(Operators = [FilterOperator.Equals])] public string DisplayTitle { get; init; } = "";
        [Filterable, Sortable] public int ReleaseYear { get; init; }
    }

    // Records what the minimal API pipeline throws: MapFerret turns it into ProblemDetails itself.
    private sealed class Recording(IFerretQueryService inner, Recorder recorder) : IFerretQueryService
    {
        public async Task<OffsetResult<T>> SearchOffsetAsync<T, TKey>(PagedQuery<T, TKey> query, CancellationToken ct = default)
            where T : class where TKey : notnull
        {
            try { return await inner.SearchOffsetAsync(query, ct); }
            catch (FerretQueryException ex) { recorder.Last = ex; throw; }
        }

        public async Task<CursorResult<T>> SearchCursorAsync<T, TKey>(PagedQuery<T, TKey> query, CancellationToken ct = default)
            where T : class where TKey : notnull
        {
            try { return await inner.SearchCursorAsync(query, ct); }
            catch (FerretQueryException ex) { recorder.Last = ex; throw; }
        }

        public Task<MultiSearchResult> MultiSearchAsync(MultiSearchQuery query, CancellationToken ct = default)
            => inner.MultiSearchAsync(query, ct);
    }

    public sealed class Recorder { public FerretQueryException? Last { get; set; } }

    private async Task<(WebApplication App, Recorder Recorder)> StartAsync(IFerretFaultHandler? faultHandler = null)
    {
        var cs = _fx.ConnectionString;
        await using (var conn = new NpgsqlConnection(cs))
        {
            await conn.ExecuteAsync("""
                DROP TABLE IF EXISTS wf_books;
                CREATE TABLE wf_books (id uuid PRIMARY KEY, display_title text NOT NULL, release_year int NOT NULL);
                """);
        }

        var recorder = new Recorder();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers()
            .PartManager.ApplicationParts.Add(new AssemblyPart(typeof(WireFieldExceptionEndToEndTests).Assembly));
        builder.Services.AddFerretMvcBinding(o => o.UseSnakeCaseFieldNames());
        builder.Services.AddFerretAspNetCore(o => o.UseSnakeCaseFieldNames());
        builder.Services.AddFerret(o => o.ScanAssembly(typeof(WfBook).Assembly).UseTrigramSearch());
        if (faultHandler is not null) builder.Services.AddSingleton(faultHandler);
        builder.Services.AddFerretDapper(async (_, ct) =>
        {
            var c = new NpgsqlConnection(cs);
            await c.OpenAsync(ct);
            return c;
        });
        var real = builder.Services.Last(d => d.ServiceType == typeof(IFerretQueryService));
        builder.Services.Remove(real);
        builder.Services.AddSingleton(recorder);
        builder.Services.Add(new ServiceDescriptor(typeof(IFerretQueryService),
            sp => new Recording((IFerretQueryService)(real.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!)), recorder),
            real.Lifetime));

        var app = builder.Build();
        app.MapControllers();
        app.MapFerret<WfBook, Guid>("/min/books");
        await app.StartAsync();
        return (app, recorder);
    }

    public static TheoryData<string, string, string> Faults => new()
    {
        { "sort=display_title:sideways", "display_title", null! },        // bad direction: wire already
        { "sort=display_title:asc", "display_title", "DisplayTitle" },   // not sortable (Core)
        { "filter=display_title:gt:x", "display_title", "DisplayTitle" }, // operator not allowed (Core)
        { "filter=release_year:gt:abc", "release_year", "ReleaseYear" },  // bad value (Core)
        { "filter=nope:eq:x", "nope", null! },                            // unknown field
    };

    // #57: the parameter and kind of each fault above, plus parameter-level faults (#56: none names the table).
    public static TheoryData<string, string, string, string> Kinds => new()
    {
        { "sort=display_title:sideways", "sort", "invalidValue", "display_title" },
        { "sort=display_title:asc", "sort", "notSortable", "display_title" },
        { "filter=display_title:gt:x", "filter", "operatorNotAllowed", "display_title" },
        { "filter=release_year:gt:abc", "filter", "invalidValue", "release_year" },
        { "filter=nope:eq:x", "filter", "unknownField", "nope" },
        { "filter=nofield", "filter", "malformed", "filter" },
        { "filter=display_title:like:x", "filter", "unknownOperator", "display_title" },
        { "q=x&fields=fooBar", "fields", "notSearchable", "fooBar" }, // raw value, not re-cased to foo_bar
        { "limit=0", "limit", "outOfRange", "limit" },
        { "limit=1&limit=2", "limit", "repeatedParameter", "limit" },
        { "count=maybe", "count", "invalidValue", "count" },
        { "page=0", "page", "outOfRange", "page" },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Problem_details_carry_parameter_and_kind_in_wire_terms(string qs, string parameter, string kind, string field)
    {
        var (app, recorder) = await StartAsync();
        await using var _ = app;

        var response = await app.GetTestClient().GetAsync("/min/books?" + qs);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("parameter").GetString().Should().Be(parameter);
        body.GetProperty("kind").GetString().Should().Be(kind);
        body.GetProperty("field").GetString().Should().Be(field);
        // #56: nothing the caller sees names the table.
        (await response.Content.ReadAsStringAsync()).Should().NotContain("wf_book");
        recorder.Last?.Message.Should().NotContain("wf_book");
    }

    private sealed class CountingHandler(Func<FerretFault, Exception?> handle) : IFerretFaultHandler
    {
        public List<FerretFault> Seen { get; } = [];
        public Exception? Handle(FerretFault fault)
        {
            lock (Seen) Seen.Add(fault);
            return handle(fault);
        }
    }

    public sealed class AppFault(FerretFault fault) : Exception(fault.Message)
    {
        public FerretFault Fault { get; } = fault;
    }

    [Theory]
    [InlineData("filter=display_title:gt:x")] // engine fault, surfaced through MapFerret's ProblemDetails mapping
    [InlineData("filter=nope:eq:x")]          // binding fault
    public async Task Fault_handler_runs_once_and_null_keeps_problem_details(string qs)
    {
        var handler = new CountingHandler(_ => null);
        var (app, _) = await StartAsync(handler);
        await using var _ = app;

        var response = await app.GetTestClient().GetAsync("/min/books?" + qs);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        handler.Seen.Should().ContainSingle().Which.Parameter.Should().Be("filter");
    }

    [Theory]
    [InlineData("filter=display_title:gt:x", "/min/books")]
    [InlineData("filter=nope:eq:x", "/min/books")]
    [InlineData("filter=display_title:gt:x", "/wf/books-handled")]
    [InlineData("filter=nope:eq:x", "/wf/books-handled")]
    public async Task Fault_handler_replacement_propagates_instead_of_problem_details(string qs, string path)
    {
        var handler = new CountingHandler(f => new AppFault(f));
        var (app, _) = await StartAsync(handler);
        await using var _ = app;

        var act = () => app.GetTestClient().GetAsync($"{path}?{qs}");

        var thrown = (await act.Should().ThrowAsync<AppFault>()).Which;
        thrown.Fault.Parameter.Should().Be("filter");
        thrown.Fault.Field.Should().Be(qs.Split('=', ':')[1]);
        handler.Seen.Should().ContainSingle();
    }

    [Theory]
    [InlineData("filter=display_title:gt:x", "/min/books")]   // engine fault: the engine calls the handler
    [InlineData("filter=nope:eq:x", "/min/books")]            // binding fault: ToResult calls it
    [InlineData("filter=display_title:gt:x", "/wf/books-handled")]
    [InlineData("filter=nope:eq:x", "/wf/books-handled")]
    public async Task Handler_rewording_via_FerretQueryException_is_a_400_with_the_new_message(string qs, string path)
    {
        var handler = new CountingHandler(f => new FerretQueryException(f with { Message = "reworded" }));
        var (app, _) = await StartAsync(handler);
        await using var _ = app;

        var response = await app.GetTestClient().GetAsync($"{path}?{qs}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("detail").GetString().Should().EndWith(": reworded");
        body.GetProperty("parameter").GetString().Should().Be("filter");
        handler.Seen.Should().ContainSingle();
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task Mvc_catch_sees_wire_field_and_property_name(string qs, string field, string? property)
    {
        var (app, _) = await StartAsync();
        await using var _ = app;

        var response = await app.GetTestClient().GetAsync("/wf/books?" + qs);
        // Faults raised while binding never reach the action; the filter answers them (already wire).
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("field").GetString().Should().Be(field);
        (body.TryGetProperty("propertyName", out var p) ? p.GetString() : null).Should().Be(property);
    }

    [Fact]
    public async Task Cursor_mode_reports_wire_field_too()
    {
        var (app, _) = await StartAsync();
        await using var _ = app;

        var body = await app.GetTestClient().GetFromJsonAsync<JsonElement>("/wf/books-cursor?sort=display_title:asc");

        body.GetProperty("field").GetString().Should().Be("display_title");
        body.GetProperty("propertyName").GetString().Should().Be("DisplayTitle");
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task Minimal_api_exception_has_wire_field_and_problem_details_stays_wire(string qs, string field, string? property)
    {
        var (app, recorder) = await StartAsync();
        await using var _ = app;

        var response = await app.GetTestClient().GetAsync("/min/books?" + qs);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("field").GetString().Should().Be(field);
        // Faults raised while binding never reach the service; only engine-side ones are recorded.
        if (recorder.Last is { } ex)
        {
            ex.Field.Should().Be(field);
            ex.PropertyName.Should().Be(property);
        }
        else
        {
            property.Should().BeNull();
        }
    }
}

[ApiController]
public sealed class WfBooksController : ControllerBase
{
    [HttpGet("/wf/books")]
    public async Task<IActionResult> Get([FromQuery] OffsetApiQuery query, [FromServices] IFerretQueryService service, CancellationToken ct)
    {
        try
        {
            var paged = query.ToPagedQuery<WireFieldExceptionEndToEndTests.WfBook, Guid>(new PaginationDefaults(25, 100));
            return Ok(await service.SearchOffsetAsync(paged, ct));
        }
        catch (FerretQueryException ex)
        {
            return Ok(new { field = ex.Field, propertyName = ex.PropertyName });
        }
    }

    // No try/catch: FerretProblemDetailsFilter (AddFerretMvcBinding) answers the fault.
    [HttpGet("/wf/books-handled")]
    public async Task<IActionResult> GetHandled([FromQuery] OffsetApiQuery query, [FromServices] IFerretQueryService service, CancellationToken ct)
    {
        var paged = query.ToPagedQuery<WireFieldExceptionEndToEndTests.WfBook, Guid>(new PaginationDefaults(25, 100));
        return Ok(await service.SearchOffsetAsync(paged, ct));
    }

    [HttpGet("/wf/books-cursor")]
    public async Task<IActionResult> GetCursor([FromQuery] CursorApiQuery query, [FromServices] IFerretQueryService service, CancellationToken ct)
    {
        try
        {
            var paged = query.ToPagedQuery<WireFieldExceptionEndToEndTests.WfBook, Guid>(new PaginationDefaults(25, 100));
            return Ok(await service.SearchCursorAsync(paged, ct));
        }
        catch (FerretQueryException ex)
        {
            return Ok(new { field = ex.Field, propertyName = ex.PropertyName });
        }
    }
}
