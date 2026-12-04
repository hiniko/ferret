using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public sealed class FerretEngineConstructionTests
{
    // A hand-built engine without a resolver would silently skip every base filter: fail closed instead.
    [Fact]
    public void Null_base_filter_resolver_throws()
    {
        var reg = EntityRegistry.Build([], new SnakeCaseNamingStrategy());

        var act = () => new FerretEngine(reg, [], new FerretRuntimeOptions(), baseFilters: null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("baseFilters");
    }
}
