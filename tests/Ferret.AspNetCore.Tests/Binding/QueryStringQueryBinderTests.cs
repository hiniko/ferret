using Ferret.Abstractions;
using Ferret.AspNetCore;
using Ferret.AspNetCore.Binding;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Ferret.AspNetCore.Tests.Binding;

public class QueryStringQueryBinderTests
{
    [Theory]
    [InlineData("page")]
    [InlineData("limit")]
    public void BindOffset_rejects_unparseable_int(string key)
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues> { [key] = "abc" });
        var act = () => QueryStringQueryBinder.BindOffset(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be(key);
    }

    [Fact]
    public void BindCursor_rejects_unparseable_limit()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues> { ["limit"] = "abc" });
        var act = () => QueryStringQueryBinder.BindCursor(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("limit");
    }

    private static FakeQueryCollection Q(string key, params string[] values)
        => new(new Dictionary<string, StringValues> { [key] = new StringValues(values) });

    private static readonly Ferret.AspNetCore.FieldNames.IFerretFieldNameResolver Names = Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity;

    [Theory]
    [InlineData("q")]
    [InlineData("limit")]
    [InlineData("page")]
    [InlineData("count")]
    public void BindOffset_rejects_repeated_scalar(string key)
    {
        var values = key is "q" or "count" ? new[] { "true", "false" } : new[] { "1", "2" };
        var act = () => QueryStringQueryBinder.BindOffset(Q(key, values), Names);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be(key);
    }

    [Theory]
    [InlineData("after")]
    [InlineData("before")]
    [InlineData("limit")]
    public void BindCursor_rejects_repeated_scalar(string key)
    {
        var act = () => QueryStringQueryBinder.BindCursor(Q(key, "1", "2"), Names);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be(key);
    }

    [Theory]
    [InlineData("q")]
    [InlineData("limit")]
    public void BindMultiSearch_rejects_repeated_scalar(string key)
    {
        var act = () => QueryStringQueryBinder.BindMultiSearch(Q(key, "1", "2"));
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be(key);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("0")]
    [InlineData("flase")]
    public void BindOffset_rejects_unparseable_count(string raw)
    {
        var act = () => QueryStringQueryBinder.BindOffset(Q("count", raw), Names);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("count");
    }

    [Fact]
    public void BindOffset_empty_count_keeps_default_false()
        => QueryStringQueryBinder.BindOffset(Q("count", ""), Names).Count.Should().BeFalse();

    [Fact]
    public void Repeated_by_design_params_are_still_accepted()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues>
        {
            ["fields"] = new StringValues(new[] { "Name", "Sku" }),
            ["sort"] = new StringValues(new[] { "Name", "Price:desc" }),
            ["filter"] = new StringValues(new[] { "Price:lt:50", "Name:eq:x" }),
        });
        var r = QueryStringQueryBinder.BindOffset(query, Names);
        r.Fields.Should().Equal("Name", "Sku");
        r.Sort.Should().HaveCount(2);
        r.Filter.Should().HaveCount(2);
    }

    [Fact]
    public void Fields_split_on_commas_and_repeated_keys()
    {
        var r = QueryStringQueryBinder.BindOffset(Q("fields", "Name, Sku,,", "Brand"), Names);
        r.Fields.Should().Equal("Name", "Sku", "Brand");
    }

    [Fact]
    public void Filter_values_keep_their_commas()
    {
        var r = QueryStringQueryBinder.BindOffset(Q("filter", "Name:in:a,b,c"), Names);
        r.Filter.Should().ContainSingle().Which.Value.Should().Be("a,b,c");
    }

    [Fact]
    public void MultiSearch_types_split_on_commas_and_repeated_keys()
        => QueryStringQueryBinder.BindMultiSearch(Q("types", "Author, Book", "Shop")).Types.Should().Equal("Author", "Book", "Shop");

    [Fact]
    public void BindOffset_maps_all_scalar_params()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues>
        {
            ["q"] = "widge",
            ["fields"] = new StringValues(new[] { "Name", "Sku" }),
            ["limit"] = "50",
            ["page"] = "2",
            ["count"] = "false",
        });

        var result = QueryStringQueryBinder.BindOffset(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity);

        result.Q.Should().Be("widge");
        result.Fields.Should().Equal("Name", "Sku");
        result.Limit.Should().Be(50);
        result.Page.Should().Be(2);
        result.Count.Should().BeFalse();
    }

    [Fact]
    public void BindOffset_maps_repeated_filter_and_sort_via_clause_parsing()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues>
        {
            ["filter"] = new StringValues(new[] { "Price:lt:50", "Name:eq:widget" }),
            ["sort"] = new StringValues(new[] { "Name", "Price:desc" }),
        });

        var result = QueryStringQueryBinder.BindOffset(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity);

        result.Filter.Should().HaveCount(2);
        result.Filter[0].Field.Should().Be("Price");
        result.Filter[0].Operator.Should().Be(FilterOperator.LessThan);
        result.Sort.Should().HaveCount(2);
        result.Sort[1].Field.Should().Be("Price");
        result.Sort[1].Direction.Should().Be(SortDirection.Descending);
    }

    [Fact]
    public void Count_defaults_to_false()
    {
        var none = new FakeQueryCollection(new Dictionary<string, StringValues>());
        var on = new FakeQueryCollection(new Dictionary<string, StringValues> { ["count"] = "true" });
        var names = Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity;

        QueryStringQueryBinder.BindOffset(none, names).Count.Should().BeFalse();
        QueryStringQueryBinder.BindOffset(on, names).Count.Should().BeTrue();
    }

    [Fact]
    public void BindOffset_uses_defaults_for_absent_params()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues>());

        var result = QueryStringQueryBinder.BindOffset(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity);

        result.Q.Should().BeNull();
        result.Fields.Should().BeEmpty();
        result.Limit.Should().BeNull();
        result.Page.Should().BeNull();
        result.Count.Should().BeFalse();
        result.Filter.Should().BeEmpty();
        result.Sort.Should().BeEmpty();
    }

    [Fact]
    public void BindCursor_maps_after()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues>
        {
            ["after"] = "tok",
            ["limit"] = "10",
        });

        var result = QueryStringQueryBinder.BindCursor(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity);

        result.After.Should().Be("tok");
        result.Before.Should().BeNull();
        result.Limit.Should().Be(10);
    }

    [Fact]
    public void BindCursor_maps_before()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues>
        {
            ["before"] = "tok",
        });

        var result = QueryStringQueryBinder.BindCursor(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity);

        result.Before.Should().Be("tok");
        result.After.Should().BeNull();
    }

    [Fact]
    public void BindCursor_uses_defaults_for_absent_params()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues>());

        var result = QueryStringQueryBinder.BindCursor(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity);

        result.After.Should().BeNull();
        result.Before.Should().BeNull();
        result.Limit.Should().BeNull();
        result.Fields.Should().BeEmpty();
        result.Filter.Should().BeEmpty();
        result.Sort.Should().BeEmpty();
    }

    [Fact]
    public void Disabled_base_filters_on_the_query_string_changes_nothing()
    {
        var query = new FakeQueryCollection(new Dictionary<string, StringValues>
        {
            ["q"] = "a",
            ["disabled_base_filters"] = "SoftDelete",
            ["DisabledBaseFilters"] = "SoftDelete",
        });

        var paged = QueryStringQueryBinder.BindOffset(query, Ferret.AspNetCore.FieldNames.FerretFieldNames.Identity).ToPagedQuery<Doc, Guid>(new PaginationDefaults(25, 100));

        paged.DisabledBaseFilters.Should().BeEmpty();
    }

    [Fact]
    public void Multi_search_empty_limit_is_absent()
    {
        var query = new QueryCollection(new Dictionary<string, StringValues> { ["q"] = "a", ["limit"] = "" });

        QueryStringQueryBinder.BindMultiSearch(query).Limit.Should().BeNull();
    }

    private sealed class Doc;

    private sealed class FakeQueryCollection : IQueryCollection
    {
        private readonly Dictionary<string, StringValues> _store;

        public FakeQueryCollection(Dictionary<string, StringValues> store) => _store = store;

        public StringValues this[string key] => _store.TryGetValue(key, out var v) ? v : StringValues.Empty;

        public int Count => _store.Count;

        public ICollection<string> Keys => _store.Keys;

        public bool ContainsKey(string key) => _store.ContainsKey(key);

        public bool TryGetValue(string key, out StringValues value) => _store.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator() => _store.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _store.GetEnumerator();
    }
}
