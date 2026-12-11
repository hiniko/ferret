using System.Net.Http.Json;
using System.Text.Json;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore.FieldNames;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ferret.AspNetCore.Tests.Endpoints.MapFerretMultiSearchTests;

namespace Ferret.AspNetCore.Tests.MultiSearch;

public class FerretMultiSearchTests
{
    private static MultiSearchEndpointOptions Options() => new MultiSearchEndpointOptions()
        .WithLimits(5, 10)
        .Entity<Author>(a => new Author { Name = a.Name, DisplayName = a.DisplayName },
            e => e.Filter(Filters.Eq("Hidden", "false")));

    private static FerretMultiSearch Create(FakeMultiSearchService fake, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        configure?.Invoke(services);
        return new FerretMultiSearch(fake, services.BuildServiceProvider());
    }

    private static readonly MultiSearchApiQuery Moby = new() { Q = "moby" };

    [Fact]
    public async Task Per_request_filters_are_anded_onto_the_definition()
    {
        var fake = new FakeMultiSearchService();
        await Create(fake).SearchAsync(Moby, Options(), f => f.For<Author>(Filters.Eq("Name", "x")));

        var filters = fake.LastQuery!.Entities.Single().Filters;
        filters.Select(c => c.Field).Should().Equal("Hidden", "Name");
    }

    [Fact]
    public async Task Per_request_filters_do_not_leak_between_calls()
    {
        var fake = new FakeMultiSearchService();
        var options = Options();
        var ms = Create(fake);
        await ms.SearchAsync(Moby, options, f => f.For<Author>(Filters.Eq("Name", "x")));
        await ms.SearchAsync(Moby, options);

        fake.LastQuery!.Entities.Single().Filters.Select(c => c.Field).Should().Equal("Hidden");
    }

    [Fact]
    public async Task Filter_for_unregistered_type_throws_InvalidOperationException()
    {
        var act = () => Create(new FakeMultiSearchService())
            .SearchAsync(Moby, Options(), f => f.For<Book>(Filters.Eq("Title", "x")));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void For_rejects_null_clauses()
    {
        FluentActions.Invoking(() => new MultiSearchRequestFilters().For<Author>(Filters.Eq("Name", "x"), null!))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Missing_q_throws_FerretQueryException()
    {
        var act = () => Create(new FakeMultiSearchService()).SearchAsync(new MultiSearchApiQuery(), Options());

        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("q");
    }

    [Fact]
    public async Task Limit_over_max_throws_FerretQueryException()
    {
        var act = () => Create(new FakeMultiSearchService())
            .SearchAsync(new MultiSearchApiQuery { Q = "x", Limit = 9999 }, Options());

        var ex = (await act.Should().ThrowAsync<FerretQueryException>()).Which;
        ex.Field.Should().Be("limit");
        ex.Reason.Should().Contain("10");
    }

    [Fact]
    public async Task Snake_case_resolver_names_hits()
    {
        var ms = Create(new FakeMultiSearchService(),
            s => s.AddSingleton(FerretFieldNames.SnakeCase));

        var response = (MultiSearchApiResponse)await ms.SearchAsync(Moby, Options());

        response.Groups[0].Hits[0].Keys.Should().BeEquivalentTo("display_name", "name");
    }

    [Fact]
    public async Task Without_resolver_hits_follow_http_json_policy()
    {
        var ms = Create(new FakeMultiSearchService(),
            s => s.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower));

        var response = (MultiSearchApiResponse)await ms.SearchAsync(Moby, Options());

        response.Groups[0].Hits[0].Keys.Should().BeEquivalentTo("display_name", "name");
    }

    [Fact]
    public async Task Mvc_binder_binds_MultiSearchApiQuery()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers()
            .PartManager.ApplicationParts.Add(new AssemblyPart(typeof(FerretMultiSearchTests).Assembly));
        builder.Services.AddFerretAspNetCore();
        builder.Services.AddFerretMvcBinding();
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        var client = app.GetTestClient();

        foreach (var path in new[] { "/ms-bind", "/ms-bind-collide" })
        {
            var res = await client.GetAsync(path + "?q=moby&types=authors,books&limit=3");
            res.EnsureSuccessStatusCode();
            (await res.Content.ReadAsStringAsync()).Should().Be("moby|authors,books|3");
        }
    }
}

[ApiController]
public sealed class MultiSearchBindingProbeController : ControllerBase
{
    [HttpGet("/ms-bind")]
    public string Bind([FromQuery] MultiSearchApiQuery query) => Echo(query);

    [HttpGet("/ms-bind-collide")]
    public string Collide([FromQuery] MultiSearchApiQuery q) => Echo(q);

    private static string Echo(MultiSearchApiQuery q) => $"{q.Q}|{string.Join(',', q.Types)}|{q.Limit}";
}
