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
    public void InvalidCursorException_is_a_FerretQueryException_with_bare_message()
    {
        var ex = new InvalidCursorException("x");

        ex.Should().BeAssignableTo<FerretQueryException>();
        ex.Field.Should().Be("cursor");
        ex.Message.Should().Be("x");
    }
}
