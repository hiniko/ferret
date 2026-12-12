using Ferret.AspNetCore.Binding;
using Ferret.AspNetCore.FieldNames;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ferret.AspNetCore.Tests.Endpoints.MapFerretMultiSearchTests;

namespace Ferret.AspNetCore.Tests.Errors;

/// <summary>#57: Kind + Parameter at the ASP.NET Core throw sites the end-to-end suite does not reach.</summary>
public sealed class FerretFaultKindTests
{
    private static readonly PaginationDefaults Defaults = new(25, 100);

    private static IQueryCollection Qs(string qs) =>
        new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(qs));

    private static FerretQueryException Fault(Action act) => act.Should().Throw<FerretQueryException>().Which;

    [Fact]
    public void After_with_before_conflicts()
    {
        var ex = Fault(() => QueryStringQueryBinder.BindCursor(Qs("after=a&before=b"), FerretFieldNames.SnakeCase)
            .ToPagedQuery<FerretProblemDetailsFilterTests.Campaign, Guid>(Defaults));
        (ex.Parameter, ex.Kind, ex.Field).Should().Be(("after", FerretFaultKind.ConflictingParameters, "after"));
    }

    [Fact]
    public void Limit_over_max_is_out_of_range()
    {
        var ex = Fault(() => QueryStringQueryBinder.BindOffset(Qs("limit=500"), FerretFieldNames.SnakeCase)
            .ToPagedQuery<FerretProblemDetailsFilterTests.Campaign, Guid>(Defaults));
        (ex.Parameter, ex.Kind, ex.Fault.Value).Should().Be(("limit", FerretFaultKind.OutOfRange, "500"));
    }

    [Fact]
    public void Requires_a_value()
    {
        var ex = Fault(() => ClauseParsing.ParseFilters(["title:eq"]));
        (ex.Parameter, ex.Kind, ex.Field).Should().Be(("filter", FerretFaultKind.Malformed, "title"));
    }

    [Fact]
    public async Task Multi_search_without_q_is_required()
    {
        var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        var ms = new FerretMultiSearch(new FakeMultiSearchService(), services);
        var options = new MultiSearchEndpointOptions().Entity<Author>(a => new Author { Name = a.Name });

        var ex = (await FluentActions.Awaiting(() => ms.SearchAsync(new MultiSearchApiQuery { Q = "" }, options))
            .Should().ThrowAsync<FerretQueryException>()).Which;

        (ex.Parameter, ex.Kind).Should().Be(("q", FerretFaultKind.Required));
    }

    [Fact]
    public void Legacy_constructor_is_unclassified_and_keeps_its_field()
    {
        var ex = new FerretQueryException("limit", "must be at least 1");
        (ex.Parameter, ex.Kind, ex.Field, ex.Message).Should().Be(("", FerretFaultKind.Other, "limit", "limit: must be at least 1"));
    }
}
