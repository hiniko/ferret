using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferret.AspNetCore.Tests.Errors;

public sealed class FerretProblemDetailsFilterTests
{
    private static async Task<WebApplication> StartAsync(Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers()
            .PartManager.ApplicationParts.Add(new AssemblyPart(typeof(FerretProblemDetailsFilterTests).Assembly));
        builder.Services.AddFerretAspNetCore(o => o.UseSnakeCaseFieldNames());
        builder.Services.AddFerretMvcBinding(o => o.UseSnakeCaseFieldNames());
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseExceptionHandler(e => e.Run(c => { c.Response.StatusCode = 500; return Task.CompletedTask; }));
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task Unknown_field_returns_400_problem_details_via_filter()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/problem-probe/bind?filter=nope:eq:x");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().Should().Be("Invalid query");
        problem.GetProperty("field").GetString().Should().Be("nope");
        problem.GetProperty("detail").GetString().Should().StartWith("nope:");
    }

    [Fact]
    public async Task Engine_error_field_is_rendered_as_wire_name()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/problem-probe/engine");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("field").GetString().Should().Be("campaign_type");
        problem.GetProperty("detail").GetString().Should().Be("campaign_type: not filterable");
    }

    [Fact]
    public async Task Parameter_names_are_not_mangled_by_the_resolver()
    {
        await using var app = await StartAsync(s =>
            s.AddSingleton<Ferret.AspNetCore.FieldNames.IFerretFieldNameResolver>(new Upper()));

        var response = await app.GetTestClient().GetAsync("/problem-probe/limit");

        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("field").GetString().Should().Be("limit");
    }

    [Fact]
    public async Task Consumer_problem_details_customisation_applies()
    {
        await using var app = await StartAsync(s =>
            s.AddProblemDetails(o => o.CustomizeProblemDetails = c => c.ProblemDetails.Extensions["svc"] = "x"));

        var response = await app.GetTestClient().GetAsync("/problem-probe/engine");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("svc").GetString().Should().Be("x");
    }

    [Fact]
    public async Task Search_on_unsearchable_list_returns_400_with_q_field()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/problem-probe/no-search");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("field").GetString().Should().Be("q");
    }

    [Fact]
    public async Task Invalid_operation_is_not_mapped()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/problem-probe/ioe");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    private sealed class Upper : Ferret.AspNetCore.FieldNames.IFerretFieldNameResolver
    {
        public string ToWire(string propertyName) => propertyName.ToUpperInvariant();
    }

    public sealed class Campaign
    {
        public string CampaignType { get; set; } = "";
    }
}

[ApiController]
[Route("problem-probe")]
public sealed class ProblemProbeController : ControllerBase
{
    [HttpGet("bind")]
    public IActionResult Bind([FromQuery] OffsetApiQuery query)
    {
        query.ToPagedQuery<FerretProblemDetailsFilterTests.Campaign, Guid>(new PaginationDefaults(25, 100));
        return Ok();
    }

    [HttpGet("engine")]
    public IActionResult Engine() => throw new FerretQueryException("CampaignType", "not filterable");

    [HttpGet("no-search")]
    public IActionResult NoSearch() => throw new FerretQueryException("q", "this list does not support search");

    [HttpGet("limit")]
    public IActionResult Limit() => throw new FerretQueryException("limit", "must be at least 1");

    [HttpGet("ioe")]
    public IActionResult Ioe() => throw new InvalidOperationException("misconfigured");
}
