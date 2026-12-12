using System.Text.Json;
using Ferret.Abstractions.Configuration;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore;
using Ferret.AspNetCore.DependencyInjection;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferret.AspNetCore.Tests.Endpoints;

/// <summary>MVC controllers get the same OpenAPI description as <c>MapFerret</c> endpoints.</summary>
public class MvcOpenApiTests
{
    [Fact]
    public async Task Offset_action_matches_the_minimal_api_parameters_and_response()
    {
        using var doc = await Document(app => app.MapFerret<MvcOpenApiProduct, int>("/min/products"));

        var mvc = Operation(doc, "/mvc/offset");
        var min = Operation(doc, "/min/products");

        Parameters(mvc).Should().BeEquivalentTo(Parameters(min));
        Parameters(mvc).Keys.Should().Contain(new[] { "q", "fields", "filter", "sort", "limit", "page", "count" });
        Ref(mvc).Should().Be(Ref(min));
        Types(mvc).Should().BeEquivalentTo(Types(min));
        Types(mvc).Should().Contain(new KeyValuePair<string, string>("limit", "integer"))
            .And.Contain(new KeyValuePair<string, string>("page", "integer"))
            .And.Contain(new KeyValuePair<string, string>("count", "boolean"))
            .And.Contain(new KeyValuePair<string, string>("q", "string"))
            .And.Contain(new KeyValuePair<string, string>("filter", "array<string>"))
            .And.Contain(new KeyValuePair<string, string>("sort", "array<string>"))
            .And.Contain(new KeyValuePair<string, string>("fields", "array<string>"));
    }

    [Fact]
    public async Task Cursor_action_documents_cursor_parameters_and_result()
    {
        using var doc = await Document(app => app.MapFerret<MvcOpenApiProduct, int>(
            "/min/products", o => o.Pagination = FerretEndpointPaginationMode.Cursor));

        var mvc = Operation(doc, "/mvc/cursor");

        Parameters(mvc).Should().BeEquivalentTo(Parameters(Operation(doc, "/min/products")));
        Parameters(mvc).Keys.Should().Contain(new[] { "after", "before" }).And.NotContain("page");
        Ref(mvc).Should().Be(Ref(Operation(doc, "/min/products")));
    }

    [Fact]
    public async Task Action_with_untyped_return_documents_parameters_and_declared_response()
    {
        using var doc = await Document(_ => { });

        var op = Operation(doc, "/mvc/untyped");

        Parameters(op).Keys.Should().Contain(new[] { "q", "filter", "sort", "limit", "page", "count" });
        Parameters(op)["filter"].Should().Contain("CampaignType");
        Parameters(op)["sort"].Should().Contain("CreatedAt");
        op.GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()
            .Should().Contain("OffsetResult");
    }

    [Fact]
    public async Task Same_named_parameter_from_elsewhere_is_left_alone()
    {
        using var doc = await Document(_ => { });

        var types = Types(Operation(doc, "/mvc/foreign-types"));
        types["types"].Should().Be("integer");
        types["limit"].Should().Be("integer");
    }

    [Fact]
    public async Task Filter_and_sort_descriptions_list_wire_field_names()
    {
        using var doc = await Document(_ => { }, o => o.UseSnakeCaseFieldNames());

        var p = Parameters(Operation(doc, "/mvc/campaigns"));
        p["filter"].Should().Contain("campaign_type");
        p["sort"].Should().Contain("created_at");
    }

    [Fact]
    public async Task Multi_search_action_documents_its_parameters()
    {
        using var doc = await Document(_ => { });

        var p = Parameters(Operation(doc, "/mvc/multi"));
        p.Keys.Should().BeEquivalentTo("q", "types", "limit");
        p["types"].Should().Contain("entity type names");
    }

    [Fact]
    public async Task Dual_mode_action_documents_both_parameter_sets_and_a_oneOf_response()
    {
        using var doc = await Document(_ => { });

        foreach (var path in new[] { "/mvc/dual-params", "/mvc/dual-responses" })
        {
            var op = Operation(doc, path);
            var p = Parameters(op);
            p.Keys.Should().Contain(new[] { "q", "filter", "sort", "limit", "page", "count", "after", "before" }, path);
            p["page"].Should().Contain("Offset");
            p["count"].Should().Contain("Offset");
            p["after"].Should().Contain("Cursor");
            p["before"].Should().Contain("Cursor");
            op.GetProperty("parameters").EnumerateArray().Select(x => x.GetProperty("name").GetString())
                .Should().OnlyHaveUniqueItems(path);

            var refs = op.GetProperty("responses").GetProperty("200").GetProperty("content")
                .GetProperty("application/json").GetProperty("schema").GetProperty("oneOf")
                .EnumerateArray().Select(x => x.GetProperty("$ref").GetString()).ToArray();
            refs.Should().HaveCount(2, path);
            refs.Should().Contain(r => r!.Contains("OffsetResult")).And.Contain(r => r!.Contains("CursorResult"));
            foreach (var r in refs)
            {
                doc.RootElement.GetProperty("components").GetProperty("schemas")
                    .TryGetProperty(r!["#/components/schemas/".Length..], out _).Should().BeTrue(r);
            }
        }
    }

    [Fact]
    public async Task Single_mode_action_keeps_a_plain_response_and_only_its_own_parameters()
    {
        using var doc = await Document(_ => { });

        var op = Operation(doc, "/mvc/offset");
        op.GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema").TryGetProperty("oneOf", out _).Should().BeFalse();
        Parameters(op).Keys.Should().NotContain(new[] { "after", "before" });
    }

    private static JsonElement Operation(JsonDocument doc, string path)
        => doc.RootElement.GetProperty("paths").GetProperty(path).GetProperty("get");

    private static Dictionary<string, string> Parameters(JsonElement op)
        => op.GetProperty("parameters").EnumerateArray().ToDictionary(
            p => p.GetProperty("name").GetString()!,
            p => p.TryGetProperty("description", out var d) ? d.GetString()! : "");

    // name -> "integer" | "array<string>" ...
    private static Dictionary<string, string> Types(JsonElement op)
        => op.GetProperty("parameters").EnumerateArray().ToDictionary(
            p => p.GetProperty("name").GetString()!,
            p =>
            {
                var schema = p.GetProperty("schema");
                var t = schema.GetProperty("type");
                // ASP.NET types numeric parameters as ["integer","null"] or ["integer","string"]
                var type = t.ValueKind == JsonValueKind.Array
                    ? t.EnumerateArray().Select(x => x.GetString()!).First(x => x != "null")
                    : t.GetString()!;
                return type == "array" ? $"array<{schema.GetProperty("items").GetProperty("type").GetString()}>" : type;
            });

    private static string? Ref(JsonElement op)
        => op.GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString();

    private static async Task<JsonDocument> Document(
        Action<WebApplication> mapMinimal, Action<FerretAspNetCoreOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers()
            .PartManager.ApplicationParts.Add(new AssemblyPart(typeof(MvcOpenApiTests).Assembly));
        builder.Services.AddFerretAspNetCore(configure);
        builder.Services.AddFerretMvcBinding(configure);
        builder.Services.AddOpenApi();

        await using var app = builder.Build();
        app.MapOpenApi();
        app.MapControllers();
        mapMinimal(app);
        await app.StartAsync();
        return JsonDocument.Parse(await app.GetTestClient().GetStringAsync("/openapi/v1.json"));
    }
}

public sealed class MvcOpenApiProduct
{
    public string Name { get; set; } = "";
}

public sealed class MvcOpenApiCampaign
{
    [Filterable] public string CampaignType { get; set; } = "";
    [Sortable] public DateTime CreatedAt { get; set; }
}

[ApiController]
public sealed class MvcOpenApiController : ControllerBase
{
    [HttpGet("/mvc/offset")]
    public ActionResult<OffsetResult<MvcOpenApiProduct>> Offset([FromQuery] OffsetApiQuery query) => throw new NotSupportedException();

    [HttpGet("/mvc/cursor")]
    public Task<ActionResult<CursorResult<MvcOpenApiProduct>>> Cursor([FromQuery] CursorApiQuery query) => throw new NotSupportedException();

    [HttpGet("/mvc/untyped")]
    [ProducesResponseType<OffsetResult<MvcOpenApiCampaign>>(200)]
    public IActionResult Untyped([FromQuery] OffsetApiQuery query) => throw new NotSupportedException();

    [HttpGet("/mvc/dual-params")]
    public ActionResult<OffsetResult<MvcOpenApiProduct>> DualParams(
        [FromQuery] OffsetApiQuery offset, [FromQuery] CursorApiQuery cursor) => throw new NotSupportedException();

    [HttpGet("/mvc/dual-responses")]
    [ProducesResponseType<OffsetResult<MvcOpenApiProduct>>(200)]
    [ProducesResponseType<CursorResult<MvcOpenApiProduct>>(200)]
    public IActionResult DualResponses([FromQuery] OffsetApiQuery query) => throw new NotSupportedException();

    [HttpGet("/mvc/foreign-types")]
    public ActionResult<OffsetResult<MvcOpenApiProduct>> ForeignTypes(
        [FromQuery] OffsetApiQuery query, [FromQuery(Name = "types")] int types) => throw new NotSupportedException();

    [HttpGet("/mvc/campaigns")]
    public ActionResult<OffsetResult<MvcOpenApiCampaign>> Campaigns([FromQuery] OffsetApiQuery query) => throw new NotSupportedException();

    [HttpGet("/mvc/multi")]
    public ActionResult<MultiSearchApiResponse> Multi([FromQuery] MultiSearchApiQuery query) => throw new NotSupportedException();
}
