using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferret.AspNetCore.Tests.Endpoints;

public class MapFerretOffsetTests : IClassFixture<MapFerretOffsetTests.Factory>
{
    private readonly Factory _factory;

    public MapFerretOffsetTests(Factory factory) => _factory = factory;

    [Fact]
    public async Task Offset_happy_path_returns_camelCase_json()
    {
        _factory.Service.Reset();
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/products");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.GetProperty("items").GetArrayLength().Should().Be(1);
        root.GetProperty("items")[0].GetProperty("name").GetString().Should().Be("Widget");
        root.GetProperty("limit").GetInt32().Should().Be(25);
        root.GetProperty("page").GetInt32().Should().Be(2);
        root.GetProperty("totalCount").GetInt32().Should().Be(7);
        root.GetProperty("hasMore").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Offset_flows_all_parameters_into_query()
    {
        _factory.Service.Reset();
        var client = _factory.CreateClient();

        var response = await client.GetAsync(
            "/api/products?q=hammer&fields=name&filter=Category:eq:tools&filter=Price:gt:5&sort=Name:desc&limit=10&page=3&count=false");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var captured = _factory.Service.LastQuery;
        captured.Should().NotBeNull();
        captured!.Search.Should().Be("hammer");
        captured.SearchFields.Should().ContainSingle().Which.Should().Be("name");
        captured.Filter.Should().HaveCount(2);
        captured.Filter[0].Field.Should().Be("Category");
        captured.Filter[0].Operator.Should().Be(FilterOperator.Equals);
        captured.Filter[1].Field.Should().Be("Price");
        captured.Filter[1].Operator.Should().Be(FilterOperator.GreaterThan);
        captured.Sort.Should().ContainSingle();
        captured.Sort[0].Field.Should().Be("Name");
        captured.Sort[0].Direction.Should().Be(SortDirection.Descending);
        captured.Limit.Should().Be(10);
        captured.Page.Should().Be(3);
        captured.RequestTotalCount.Should().BeFalse();
    }

    [Fact]
    public async Task Count_param_flows_through()
    {
        _factory.Service.Reset();
        var client = _factory.CreateClient();

        (await client.GetAsync("/api/products?count=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Service.LastQuery!.RequestTotalCount.Should().BeTrue();

        _factory.Service.Reset();
        (await client.GetAsync("/api/products")).StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Service.LastQuery!.RequestTotalCount.Should().BeFalse();
    }

    [Fact]
    public async Task Uncounted_total_serialises_as_null_even_when_host_ignores_nulls()
    {
        var service = new CapturingQueryService { TotalCount = null };
        await using var app = MapFerretTestApp.Build(service, s => s.ConfigureHttpJsonOptions(
            o => o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull));
        await app.StartAsync();

        var json = await app.GetTestClient().GetStringAsync("/api/products");
        using var doc = JsonDocument.Parse(json);

        doc.RootElement.GetProperty("totalCount").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Page_flows_through_unchanged()
    {
        _factory.Service.Reset();
        var response = await _factory.CreateClient().GetAsync("/api/products?page=1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Service.LastQuery!.Page.Should().Be(1);
    }

    [Fact]
    public async Task Offset_limit_over_max_returns_400_problem_with_max_in_detail()
    {
        _factory.Service.Reset();
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/products?limit=9999");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("detail").GetString().Should().Contain("100");
    }

    [Fact]
    public async Task Engine_FerretQueryException_returns_400()
    {
        _factory.Service.Reset();
        _factory.Service.Throw = new FerretQueryException("Name", "not filterable");

        var response = await _factory.CreateClient().GetAsync("/api/products");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("field").GetString().Should().Be("Name");
        problem.GetProperty("title").GetString().Should().Be("Invalid query");
    }

    [Fact]
    public async Task Engine_InvalidOperationException_returns_500()
    {
        _factory.Service.Reset();
        _factory.Service.Throw = new InvalidOperationException("misconfigured");

        var response = await _factory.CreateClient().GetAsync("/api/products");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task Malformed_filter_returns_400_problem()
    {
        _factory.Service.Reset();

        var response = await _factory.CreateClient().GetAsync("/api/products?filter=nofield");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("field").GetString().Should().Be("filter");
    }

    [Fact]
    public async Task Malformed_sort_returns_400_problem()
    {
        _factory.Service.Reset();

        var response = await _factory.CreateClient().GetAsync("/api/products?sort=Name:sideways");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    public sealed class CapturingQueryService : IFerretQueryService
    {
        public object? LastQueryRaw { get; private set; }

        public PagedQuery<Product, int>? LastQuery => LastQueryRaw as PagedQuery<Product, int>;

        public Exception? Throw { get; set; }

        public int? TotalCount { get; set; } = 7;

        public void Reset()
        {
            LastQueryRaw = null;
            Throw = null;
        }

        public Task<OffsetResult<T>> SearchOffsetAsync<T, TKey>(
            PagedQuery<T, TKey> query,
            CancellationToken ct = default)
            where T : class
            where TKey : notnull
        {
            LastQueryRaw = query;
            if (Throw is not null) throw Throw;
            var items = new[] { (object)new Product { Name = "Widget" } };
            var result = new OffsetResult<T>
            {
                Items = items.Cast<T>().ToArray(),
                Limit = 25,
                Page = 2,
                TotalCount = TotalCount,
                HasMore = true,
            };
            return Task.FromResult(result);
        }

        public Task<CursorResult<T>> SearchCursorAsync<T, TKey>(
            PagedQuery<T, TKey> query,
            CancellationToken ct = default)
            where T : class
            where TKey : notnull
            => throw new NotImplementedException();

        public Task<MultiSearchResult> MultiSearchAsync(
            MultiSearchQuery query,
            CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    public sealed class Product
    {
        public string Name { get; set; } = "";
        public string Category { get; set; } = "";
        public decimal Price { get; set; }
    }

    public sealed class Factory : IAsyncLifetime
    {
        private WebApplication? _app;

        public CapturingQueryService Service { get; } = new();

        public async Task InitializeAsync()
        {
            _app = MapFerretTestApp.Build(Service);
            await _app.StartAsync();
        }

        public HttpClient CreateClient() => _app!.GetTestClient();

        public async Task DisposeAsync()
        {
            if (_app is not null)
            {
                await _app.DisposeAsync();
            }
        }
    }
}
