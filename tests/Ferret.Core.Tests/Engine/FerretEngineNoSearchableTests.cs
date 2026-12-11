using System.Data.Common;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public sealed class FerretEngineNoSearchableTests
{
    private sealed class NoSearchable
    {
        public Guid Id { get; init; }
    }

    private sealed class Session : IFerretSession
    {
        public ISqlDialect Dialect { get; } = new PostgresDialect();
        public IEntityHydrator Hydrator => throw new NotSupportedException();
        public Task<DbConnection> OpenConnectionAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("OPEN_CONNECTION_REACHED");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static FerretEngine Engine() =>
        new(EntityRegistry.Build([typeof(NoSearchable)], new SnakeCaseNamingStrategy()), [],
            new FerretRuntimeOptions(), new BaseFilterResolver([], new BaseFilterOptions()));

    [Fact]
    public async Task Offset_search_on_entity_without_searchable_is_a_caller_fault()
    {
        var query = new PagedQuery<NoSearchable, Guid> { Search = "x", Mode = PaginationMode.Offset };
        var act = () => Engine().SearchOffsetAsync(new Session(), query);
        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("q");
    }

    [Fact]
    public async Task Cursor_search_on_entity_without_searchable_is_a_caller_fault()
    {
        var query = new PagedQuery<NoSearchable, Guid> { Search = "x", Mode = PaginationMode.Cursor };
        var act = () => Engine().SearchCursorAsync(new Session(), query);
        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("q");
    }
}
