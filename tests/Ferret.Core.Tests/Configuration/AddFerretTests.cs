using Ferret.Abstractions;
using Ferret.Abstractions.Configuration;
using Ferret.Core.Configuration;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Ferret.Core.Tests.Configuration;

public class AddFerretTests
{
    [SearchableEntity]
    public sealed class Product : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Name { get; init; } = "";
    }

    [Fact]
    public void AddFerret_registers_engine_and_dialect_and_registry()
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(opts => opts
            .ScanAssembly(typeof(Product).Assembly));
        var sp = sc.BuildServiceProvider();

        sp.GetRequiredService<IFerretEngine>().Should().NotBeNull();
        sp.GetRequiredService<ISqlDialect>().Should().BeOfType<PostgresDialect>();
        sp.GetRequiredService<EntityRegistry>().Get<Product>().Should().NotBeNull();
    }

    [Fact]
    public void Page_numbering_defaults_to_one_based_and_flows_to_runtime_and_pagination_options()
    {
        var def = Build(o => { });
        def.GetRequiredService<FerretRuntimeOptions>().PageNumbering.Should().Be(PageNumbering.OneBased);
        def.GetRequiredService<IOptions<PaginationOptions>>().Value.PageNumbering.Should().Be(PageNumbering.OneBased);

        var zero = Build(o => o.UsePageNumbering(PageNumbering.ZeroBased));
        zero.GetRequiredService<FerretRuntimeOptions>().PageNumbering.Should().Be(PageNumbering.ZeroBased);
        zero.GetRequiredService<IOptions<PaginationOptions>>().Value.PageNumbering.Should().Be(PageNumbering.ZeroBased);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void UseFerretSchema_rejects_null_or_blank(string? schema)
    {
        var act = () => new FerretOptions().UseFerretSchema(schema!);
        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("schema");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(FerretOptions.MaxSortedSearchCandidateLimit + 1)]
    public void WithSortedSearchCandidateLimit_rejects_out_of_range(int limit)
    {
        var act = () => new FerretOptions().WithSortedSearchCandidateLimit(limit);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void WithSortedSearchCandidateLimit_accepts_max_and_flows_to_runtime()
    {
        var sp = Build(o => o.WithSortedSearchCandidateLimit(FerretOptions.MaxSortedSearchCandidateLimit));
        sp.GetRequiredService<FerretRuntimeOptions>().SortedSearchCandidateLimit
            .Should().Be(FerretOptions.MaxSortedSearchCandidateLimit);
    }

    private static ServiceProvider Build(Action<FerretOptions> configure)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => { o.ScanAssembly(typeof(Product).Assembly); configure(o); });
        return sc.BuildServiceProvider();
    }
}
