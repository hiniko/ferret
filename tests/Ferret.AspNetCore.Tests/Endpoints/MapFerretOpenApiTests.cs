using System.Net;
using System.Text.Json;
using Ferret.Abstractions.Configuration;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore;
using Ferret.AspNetCore.DependencyInjection;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferret.AspNetCore.Tests.Endpoints;

public class MapFerretOpenApiTests
{
    [Fact]
    public async Task Offset_endpoint_is_documented_with_tag_response_and_query_parameters()
    {
        await using var app = BuildApp(builder => builder.MapFerret<Product, int>("/api/products"));

        var client = app.GetTestClient();
        var response = await client.GetAsync("/openapi/v1.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var operation = root
            .GetProperty("paths")
            .GetProperty("/api/products")
            .GetProperty("get");

        operation.GetProperty("tags").EnumerateArray()
            .Select(t => t.GetString())
            .Should().Contain("Ferret");

        var ok = operation.GetProperty("responses").GetProperty("200");
        ok.GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").TryGetProperty("$ref", out _).Should().BeTrue();

        operation.GetProperty("responses").TryGetProperty("400", out _).Should().BeTrue();

        var paramNames = operation.GetProperty("parameters").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString())
            .ToArray();

        paramNames.Should().Contain(new[] { "q", "fields", "filter", "sort", "limit" });
        paramNames.Should().Contain("page");
        paramNames.Should().Contain("count");

        var types = operation.GetProperty("parameters").EnumerateArray().ToDictionary(
            p => p.GetProperty("name").GetString()!,
            p => p.GetProperty("schema").GetProperty("type").GetString());
        types["limit"].Should().Be("integer");
        types["page"].Should().Be("integer");
        types["count"].Should().Be("boolean");
        types["q"].Should().Be("string");
        types["filter"].Should().Be("array");
        types["sort"].Should().Be("array");
        types["fields"].Should().Be("array");
    }

    [Fact]
    public async Task Count_description_says_opt_in()
    {
        await using var app = BuildApp(builder => builder.MapFerret<Product, int>("/api/products"));

        var json = await app.GetTestClient().GetStringAsync("/openapi/v1.json");
        using var doc = JsonDocument.Parse(json);
        var count = doc.RootElement.GetProperty("paths").GetProperty("/api/products").GetProperty("get")
            .GetProperty("parameters").EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == "count");

        count.GetProperty("description").GetString().Should().Be(
            "Set to true to compute the total count. Off by default; vector and hybrid search never count (the total is null).");
    }

    [Fact]
    public async Task Offset_result_total_count_schema_is_nullable()
    {
        await using var app = BuildApp(builder => builder.MapFerret<Product, int>("/api/products"));

        var json = await app.GetTestClient().GetStringAsync("/openapi/v1.json");
        using var doc = JsonDocument.Parse(json);
        var schemas = doc.RootElement.GetProperty("components").GetProperty("schemas");
        var result = schemas.EnumerateObject().Single(s => s.Name.StartsWith("OffsetResult", StringComparison.Ordinal)).Value;
        var total = result.GetProperty("properties").GetProperty("totalCount");

        var nullable = (total.TryGetProperty("type", out var t) && t.ToString().Contains("null", StringComparison.Ordinal))
            || (total.TryGetProperty("nullable", out var n) && n.GetBoolean());
        nullable.Should().BeTrue(total.ToString());
    }

    [Fact]
    public async Task Cursor_endpoint_documents_cursor_specific_parameters()
    {
        await using var app = BuildApp(builder => builder.MapFerret<Product, int>(
            "/api/products",
            options => options.Pagination = FerretEndpointPaginationMode.Cursor));

        var client = app.GetTestClient();
        var response = await client.GetAsync("/openapi/v1.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        var operation = doc.RootElement
            .GetProperty("paths")
            .GetProperty("/api/products")
            .GetProperty("get");

        var paramNames = operation.GetProperty("parameters").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString())
            .ToArray();

        paramNames.Should().Contain(new[] { "after", "before" });
    }

    [Fact]
    public async Task WithTags_chaining_overrides_tag_in_document()
    {
        await using var app = BuildApp(builder =>
            builder.MapFerret<Product, int>("/api/products").WithTags("Catalog"));

        var client = app.GetTestClient();
        var response = await client.GetAsync("/openapi/v1.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        var operation = doc.RootElement
            .GetProperty("paths")
            .GetProperty("/api/products")
            .GetProperty("get");

        operation.GetProperty("tags").EnumerateArray()
            .Select(t => t.GetString())
            .Should().Contain("Catalog");
    }

    [Fact]
    public async Task Filter_and_sort_descriptions_list_wire_field_names()
    {
        await using var app = BuildApp(
            b => b.MapFerret<Binding.FieldNameTranslationTests.Campaign, Guid>("/api/campaigns"),
            o => o.UseSnakeCaseFieldNames());

        var json = await app.GetTestClient().GetStringAsync("/openapi/v1.json");
        using var doc = JsonDocument.Parse(json);
        var descriptions = doc.RootElement.GetProperty("paths").GetProperty("/api/campaigns").GetProperty("get")
            .GetProperty("parameters").EnumerateArray()
            .ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("description").GetString()!);

        descriptions["filter"].Should().Contain("campaign_type");
        descriptions["sort"].Should().Contain("created_at");
    }

    [Theory]
    [InlineData(PageNumbering.OneBased, "1-based")]
    [InlineData(PageNumbering.ZeroBased, "0-based")]
    public async Task Page_description_follows_numbering(PageNumbering numbering, string expected)
    {
        await using var app = BuildApp(
            b => b.MapFerret<Product, int>("/api/products"),
            configureServices: s => s.Configure<PaginationOptions>(o => o.PageNumbering = numbering));

        var json = await app.GetTestClient().GetStringAsync("/openapi/v1.json");
        using var doc = JsonDocument.Parse(json);
        var page = doc.RootElement.GetProperty("paths").GetProperty("/api/products").GetProperty("get")
            .GetProperty("parameters").EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == "page");

        page.GetProperty("description").GetString().Should().Contain(expected);
    }

    private static WebApplication BuildApp(
        Action<WebApplication> map,
        Action<Ferret.AspNetCore.DependencyInjection.FerretAspNetCoreOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddFerretAspNetCore(configure);
        builder.Services.AddOpenApi();
        configureServices?.Invoke(builder.Services);
        builder.Services.AddSingleton<IFerretQueryService>(new StubQueryService());

        var openApiServices = builder.Services
            .Where(s => s.ServiceType.FullName!.Contains("OpenApi"))
            .Select(s => $"{(s.IsKeyedService ? "keyed:" + s.ServiceKey : "plain")} {s.ServiceType.FullName}")
            .ToArray();
        System.IO.File.WriteAllLines("/tmp/openapi_services.txt", openApiServices);

        var app = builder.Build();
        app.MapOpenApi();
        map(app);
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    private sealed class StubQueryService : IFerretQueryService
    {
        public Task<OffsetResult<T>> SearchOffsetAsync<T, TKey>(
            PagedQuery<T, TKey> query,
            CancellationToken ct = default)
            where T : class
            where TKey : notnull
            => Task.FromResult(new OffsetResult<T> { Items = Array.Empty<T>() });

        public Task<CursorResult<T>> SearchCursorAsync<T, TKey>(
            PagedQuery<T, TKey> query,
            CancellationToken ct = default)
            where T : class
            where TKey : notnull
            => Task.FromResult(new CursorResult<T> { Items = Array.Empty<T>() });

        public Task<MultiSearchResult> MultiSearchAsync(
            MultiSearchQuery query,
            CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    public sealed class Product
    {
        public string Name { get; set; } = "";
    }
}
