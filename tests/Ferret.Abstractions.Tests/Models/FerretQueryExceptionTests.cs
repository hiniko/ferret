using Ferret.Abstractions.Models;
using FluentAssertions;
using Xunit;

namespace Ferret.Abstractions.Tests.Models;

public class FerretQueryExceptionTests
{
    [Fact]
    public void Message_and_fields()
    {
        var ex = new FerretQueryException("limit", "must be at least 1");

        ex.Message.Should().Be("limit: must be at least 1");
        ex.Field.Should().Be("limit");
        ex.Reason.Should().Be("must be at least 1");
        ex.ParamName.Should().BeNull();
        ex.Should().BeAssignableTo<ArgumentException>();
        new FerretQueryException(null, "bad").Message.Should().Be("bad");
    }

    [Fact]
    public void Shipped_four_argument_constructor_still_works()
    {
        var inner = new InvalidOperationException();
#pragma warning disable CS0618 // the 0.4.0 shape, kept for binary compatibility
        var ex = new FerretQueryException("display_title", "not filterable", "DisplayTitle", inner);
#pragma warning restore CS0618

        (ex.Field, ex.PropertyName, ex.Kind, ex.Message).Should()
            .Be(("display_title", "DisplayTitle", FerretFaultKind.Other, "display_title: not filterable"));
        ex.InnerException.Should().BeSameAs(inner);
    }

    [Fact]
    public void InvalidCursorException_is_a_FerretQueryException_with_bare_message()
    {
        var ex = new InvalidCursorException("x");

        ex.Should().BeAssignableTo<FerretQueryException>();
        ex.Field.Should().Be("cursor");
        ex.Message.Should().Be("x");
    }
}
