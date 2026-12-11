using Ferret.Abstractions;
using Ferret.Abstractions.Models;
using Ferret.AspNetCore;
using FluentAssertions;
using Xunit;

namespace Ferret.AspNetCore.Tests.Binding;

public class OffsetApiQueryBindingTests
{
    [Fact]
    public void ToPagedQuery_sets_offset_mode_applies_default_limit_and_does_not_count()
    {
        var q = new OffsetApiQuery { Page = 1 };
        var d = new PaginationDefaults(25, 100);
        var pq = q.ToPagedQuery<Widget, Guid>(d);
        pq.Mode.Should().Be(PaginationMode.Offset);
        pq.Limit.Should().Be(25);
        pq.Page.Should().Be(1);
        pq.RequestTotalCount.Should().BeFalse();
    }

    [Fact]
    public void Count_true_requests_total()
    {
        var pq = new OffsetApiQuery { Count = true }.ToPagedQuery<Widget, Guid>(new PaginationDefaults(25, 100));
        pq.RequestTotalCount.Should().BeTrue();
    }

    [Fact]
    public void ToPagedQuery_uses_supplied_limit()
    {
        var q = new OffsetApiQuery { Limit = 50 };
        var pq = q.ToPagedQuery<Widget, Guid>(new PaginationDefaults(25, 100));
        pq.Limit.Should().Be(50);
    }

    [Fact]
    public void Limit_over_max_throws_FerretQueryException()
    {
        var q = new OffsetApiQuery { Limit = 500 };
        var d = new PaginationDefaults(25, 100);
        Action act = () => q.ToPagedQuery<Widget, Guid>(d);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("limit");
        act.Should().Throw<FerretQueryException>().WithMessage("*100*");
    }

    [Fact]
    public void Limit_below_one_throws_FerretQueryException()
    {
        var q = new OffsetApiQuery { Limit = 0 };
        Action act = () => q.ToPagedQuery<Widget, Guid>(new PaginationDefaults(25, 100));
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("limit");
    }

    [Fact]
    public void ToPagedQuery_forwards_q_fields_filter_sort()
    {
        var q = new OffsetApiQuery
        {
            Q = "widge",
            Fields = ["Name"],
            Sort = [new SortClause { Field = "Name", Direction = SortDirection.Ascending }],
            Filter = [new FilterClause { Field = "Price", Operator = FilterOperator.LessThan, Value = "50" }],
        };
        var pq = q.ToPagedQuery<Widget, Guid>(new PaginationDefaults(25, 100));
        pq.Search.Should().Be("widge");
        pq.SearchFields.Should().Equal("Name");
        pq.Sort.Should().HaveCount(1);
        pq.Filter.Should().HaveCount(1);
    }

    private sealed class Widget : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = "";
        public decimal Price { get; init; }
    }
}
