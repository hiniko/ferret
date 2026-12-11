using Ferret.Core.Engine;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public class HybridDepthTests
{
    [Theory]
    [InlineData(0, 11, 5, 55)]
    [InlineData(int.MaxValue - 100, 26, 5, int.MaxValue)]
    [InlineData(2_000_000_000, 26, 5, int.MaxValue)]
    public void Depth_is_window_times_candidate_depth_and_never_overflows(int offset, int fetch, int candidateDepth, int expected) =>
        FerretEngine.HybridDepth(offset, fetch, candidateDepth).Should().Be(expected);
}
