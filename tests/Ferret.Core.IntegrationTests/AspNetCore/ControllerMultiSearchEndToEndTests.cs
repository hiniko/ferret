using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore;
using Ferret.AspNetCore.DependencyInjection;
using Ferret.Core.Backends.FullText;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Core.IntegrationTests.Tenancy;
using Ferret.Hydration.Dapper.DependencyInjection;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.AspNetCore;

/// <summary>
/// WP6 acceptance: an MVC controller calls <see cref="FerretMultiSearch"/> with a per-request filter,
/// under Postgres RLS, the soft-delete base filter and snake_case wire names. One searchable entity per table.
/// </summary>
[Trait("Category", "Integration")]
[Collection("postgres")]
public sealed class ControllerMultiSearchEndToEndTests
{
    private readonly PostgresFixture _fx;
    private readonly List<Guid> _deleted = [];
    private Exception? _unhandled;

    public ControllerMultiSearchEndToEndTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "ms_campaigns")]
    public sealed class MsCampaign : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        [Searchable] public string Name { get; init; } = "";
        [Filterable] public string Status { get; init; } = "";
        public DateTime? DeletedAt { get; init; }
    }

    [SearchableEntity(Table = "ms_contacts")]
    public sealed class MsContact : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        [Searchable] public string DisplayName { get; init; } = "";
        public DateTime? DeletedAt { get; init; }
    }

    [SearchableEntity(Table = "ms_notes")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class MsNote : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
        public DateTime? DeletedAt { get; init; }
    }

    private async Task<WebApplication> StartAsync()
    {
        await SeedAsync();
        var cs = _fx.ConnectionString;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers()
            .PartManager.ApplicationParts.Add(new AssemblyPart(typeof(ControllerMultiSearchEndToEndTests).Assembly));
        builder.Services.AddFerretMvcBinding(o => o.UseSnakeCaseFieldNames());
        builder.Services.AddFerret(o =>
        {
            o.ScanAssembly(typeof(MsCampaign).Assembly)
                .UseTrigramSearch()
                .UseFullTextSearch(ft => ft.DefaultConfig = "simple")
                .BaseFilters.SoftDelete("DeletedAt", SoftDeleteKind.NullTimestamp);
        });
        builder.Services.AddFerretDapper((_, ct) => RlsHarness.TenantConnection(cs, RlsHarness.TenantA)(ct));

        var app = builder.Build();
        app.UseExceptionHandler(e => e.Run(c =>
        {
            _unhandled = c.Features.Get<IExceptionHandlerFeature>()?.Error;
            c.Response.StatusCode = 500;
            return Task.CompletedTask;
        }));
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private static Dictionary<string, JsonElement[]> Groups(JsonElement body) =>
        body.GetProperty("groups").EnumerateArray().ToDictionary(
            g => g.GetProperty("entityType").GetString()!,
            g => g.GetProperty("hits").EnumerateArray().ToArray());

    [Fact]
    public async Task Controller_multi_search_respects_rls_base_filters_and_per_request_filter()
    {
        await using var app = await StartAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Status", "open");

        var response = await client.GetAsync("/ms-search?q=acme");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var groups = Groups(await response.Content.ReadFromJsonAsync<JsonElement>());
        groups.Should().HaveCount(3);
        groups["ms_campaigns"].Should().HaveCount(1);
        groups["ms_contacts"].Should().HaveCount(2);
        groups["ms_notes"].Should().HaveCount(2);
        foreach (var hit in groups.Values.SelectMany(h => h))
        {
            hit.GetProperty("tenant_id").GetGuid().Should().Be(RlsHarness.TenantA);
            _deleted.Should().NotContain(hit.GetProperty("id").GetGuid());
        }
    }

    [Fact]
    public async Task Without_per_request_filter_campaigns_has_two()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/ms-search?q=acme");

        var groups = Groups(await response.Content.ReadFromJsonAsync<JsonElement>());
        groups["ms_campaigns"].Should().HaveCount(2);
    }

    [Fact]
    public async Task Bad_limit_is_400_problem_details()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/ms-search?q=acme&limit=99");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("field").GetString().Should().Be("limit");
    }

    [Fact]
    public async Task Per_request_filter_on_non_filterable_field_applies()
    {
        // Per-request filters are server-only, so trusted like base filters (#35).
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/ms-search-trusted?q=acme");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var groups = Groups(await response.Content.ReadFromJsonAsync<JsonElement>());
        groups["ms_campaigns"].Should().ContainSingle()
            .Which.GetProperty("name").GetString().Should().Be("acme 1");
    }

    [Fact]
    public async Task Per_request_filter_on_unmapped_property_is_a_500_not_a_400()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/ms-search-bad?q=acme");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        _unhandled.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("Nope");
    }

    private async Task SeedAsync()
    {
        _deleted.Clear();
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var ftTable = FullTextSidecarNaming.TableName("ms_notes", ft);
        var ftCol = FullTextSidecarNaming.ColumnName("content", ft);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS ms_campaigns, ms_contacts, ms_notes, "{ftTable}" CASCADE;
            CREATE TABLE ms_campaigns (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, name text NOT NULL, status text NOT NULL, deleted_at timestamptz NULL);
            CREATE TABLE ms_contacts (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, display_name text NOT NULL, deleted_at timestamptz NULL);
            CREATE TABLE ms_notes (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL, deleted_at timestamptz NULL);
            {FullTextDdlBuilder.CreateSidecarTable(ftTable, null, "ms_notes", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(ftTable, null, ftCol)}
            """);

        // TenantA: 3 rows per table (the 3rd soft-deleted; campaign 2 closed). TenantB: 4 rows per table.
        foreach (var (tenant, count) in new[] { (RlsHarness.TenantA, 3), (RlsHarness.TenantB, 4) })
        {
            for (var i = 1; i <= count; i++)
            {
                var id = Guid.NewGuid();
                var deleted = tenant == RlsHarness.TenantA && i == 3 ? (DateTime?)DateTime.UtcNow : null;
                if (deleted is not null) { _deleted.Add(id); }
                var text = $"acme {i}";
                var status = tenant == RlsHarness.TenantA && i == 2 ? "closed" : "open";
                await conn.ExecuteAsync("INSERT INTO ms_campaigns VALUES (@id, @tenant, @text, @status, @deleted)",
                    new { id, tenant, text, status, deleted });
                await conn.ExecuteAsync("INSERT INTO ms_contacts VALUES (@id, @tenant, @text, @deleted)",
                    new { id, tenant, text, deleted });
                await conn.ExecuteAsync("INSERT INTO ms_notes VALUES (@id, @tenant, @text, @deleted)",
                    new { id, tenant, text, deleted });
            }
        }
        await conn.ExecuteAsync(
            $"""INSERT INTO "{ftTable}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM ms_notes;""");

        foreach (var table in new[] { "ms_campaigns", "ms_contacts", "ms_notes" })
        {
            await RlsHarness.EnableAsync(conn, table);
        }
        await RlsHarness.GrantAsync(conn, "public");
    }
}

// Top level: MVC only discovers public non-nested controllers.
[ApiController]
public sealed class MsSearchController : ControllerBase
{
    private static readonly MultiSearchEndpointOptions Search = new MultiSearchEndpointOptions()
        .WithLimits(10, 25)
        .Entity<ControllerMultiSearchEndToEndTests.MsCampaign>(c => new ControllerMultiSearchEndToEndTests.MsCampaign { Id = c.Id, Name = c.Name, TenantId = c.TenantId })
        .Entity<ControllerMultiSearchEndToEndTests.MsContact>(c => new ControllerMultiSearchEndToEndTests.MsContact { Id = c.Id, DisplayName = c.DisplayName, TenantId = c.TenantId })
        .Entity<ControllerMultiSearchEndToEndTests.MsNote>(n => new ControllerMultiSearchEndToEndTests.MsNote { Id = n.Id, Body = n.Body, TenantId = n.TenantId });

    [HttpGet("/ms-search")]
    public async Task<IActionResult> Get(
        [FromQuery] MultiSearchApiQuery query,
        [FromServices] FerretMultiSearch ms,
        [FromHeader(Name = "X-Status")] string? status,
        CancellationToken ct)
        => Ok(await ms.SearchAsync(query, Search,
            status is null ? null : f => f.For<ControllerMultiSearchEndToEndTests.MsCampaign>(Filters.Eq("Status", status)), ct));

    // Code-supplied clause on a non-[Filterable] field: trusted, applies.
    [HttpGet("/ms-search-trusted")]
    public async Task<IActionResult> Trusted(
        [FromQuery] MultiSearchApiQuery query,
        [FromServices] FerretMultiSearch ms,
        CancellationToken ct)
        => Ok(await ms.SearchAsync(query, Search, f => f.For<ControllerMultiSearchEndToEndTests.MsCampaign>(Filters.Eq("Name", "acme 1")), ct));

    // Code-supplied clause on an unmapped property: a server fault, not a 400.
    [HttpGet("/ms-search-bad")]
    public async Task<IActionResult> Bad(
        [FromQuery] MultiSearchApiQuery query,
        [FromServices] FerretMultiSearch ms,
        CancellationToken ct)
        => Ok(await ms.SearchAsync(query, Search, f => f.For<ControllerMultiSearchEndToEndTests.MsCampaign>(Filters.Eq("Nope", "acme")), ct));
}
