using Ferret.Abstractions.Querying;
using Ferret.Core.DependencyInjection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Ferret.EntityFrameworkCore.Tests;

/// <summary>
/// WP4: EF hydration vs Ferret's SQL. Ferret's base filter covers SoftDelete only; EF also filters Archived.
/// </summary>
[Collection("postgres")]
public sealed class QueryFilterHydrationTests
{
    private readonly PostgresFixture _fixture;

    public QueryFilterHydrationTests(PostgresFixture fixture) => _fixture = fixture;

    [SearchableEntity(Table = "qf_docs")]
    [BaseFilter("SoftDelete", "DeletedAt", FilterOperator.IsNull)]
    public sealed class QfDoc
    {
        public Guid Id { get; init; }
        [Searchable] public string Body { get; init; } = "";
        public DateTime? DeletedAt { get; init; }
        public bool Archived { get; init; }
    }

    private sealed class QfContext(DbContextOptions<QfContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<QfDoc>(b =>
            {
                b.ToTable("qf_docs");
                b.HasKey(e => e.Id);
                b.Property(e => e.Id).HasColumnName("id");
                b.Property(e => e.Body).HasColumnName("body");
                b.Property(e => e.DeletedAt).HasColumnName("deleted_at");
                b.Property(e => e.Archived).HasColumnName("archived");
                b.HasQueryFilter("SoftDelete", d => d.DeletedAt == null);
                b.HasQueryFilter("Archived", d => !d.Archived);
            });
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Capture(Entries);
        public void Dispose() { }

        private sealed class Capture(List<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (entries) entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private async Task<ServiceProvider> BuildAsync(QueryFilterMode? mode, CaptureProvider? logs = null)
    {
        var connStr = _fixture.UniqueConnectionString();
        var opts = new DbContextOptionsBuilder<QfContext>().UseNpgsql(connStr).Options;
        await using (var ctx = new QfContext(opts))
            await ctx.Database.EnsureCreatedAsync();

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE EXTENSION IF NOT EXISTS pg_trgm;
                CREATE INDEX IF NOT EXISTS ix_qf_docs_body_gist_trgm ON qf_docs USING gist ((body::text) gist_trgm_ops);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var ctx = new QfContext(opts))
        {
            for (var i = 0; i < 3; i++) ctx.Add(new QfDoc { Id = Guid.NewGuid(), Body = $"ferret live {i}" });
            ctx.Add(new QfDoc { Id = Guid.NewGuid(), Body = "ferret deleted", DeletedAt = DateTime.UtcNow });
            ctx.Add(new QfDoc { Id = Guid.NewGuid(), Body = "ferret archived", Archived = true });
            await ctx.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging(b => { if (logs is not null) b.AddProvider(logs); });
        services.AddDbContext<QfContext>(o => o.UseNpgsql(connStr));
        services.AddFerret(o => o.ScanAssembly(typeof(QfDoc).Assembly).UseTrigramSearch());
        services.AddFerretEntityFrameworkCore<QfContext>(o =>
        {
            if (mode is { } m) o.Hydration.QueryFilters = m;
        });
        return services.BuildServiceProvider();
    }

    private static Task<OffsetResult<QfDoc>> SearchAsync(IServiceScope scope, params string[] disabled) =>
        scope.ServiceProvider.GetRequiredService<IFerretQueryService>().SearchOffsetAsync<QfDoc, Guid>(
            new PagedQuery<QfDoc, Guid>
            {
                Mode = PaginationMode.Offset, Search = "ferret", Limit = 25, DisabledBaseFilters = disabled, RequestTotalCount = true,
            });

    [Fact]
    public async Task Respect_is_todays_behaviour()
    {
        await using var sp = await BuildAsync(null);
        using var scope = sp.CreateScope();

        var r = await SearchAsync(scope);

        r.Items.Should().HaveCount(3).And.OnlyContain(d => d.DeletedAt == null && !d.Archived);
        r.TotalCount.Should().Be(4);   // Ferret has no base filter for Archived
    }

    [Fact]
    public async Task Ignore_makes_Ferret_sql_the_single_source_of_truth()
    {
        await using var sp = await BuildAsync(QueryFilterMode.Ignore);
        using var scope = sp.CreateScope();

        var r = await SearchAsync(scope);

        r.Items.Should().HaveCount(4);
        r.TotalCount.Should().Be(4);
    }

    [Fact]
    public async Task Respect_with_bypass_hydrates_the_bypassed_rows()
    {
        await using var sp = await BuildAsync(null);
        using var scope = sp.CreateScope();

        var r = await SearchAsync(scope, "SoftDelete");

        r.Items.Should().HaveCount(4).And.Contain(d => d.DeletedAt != null).And.OnlyContain(d => !d.Archived);
        r.TotalCount.Should().Be(5);
    }

    [Fact]
    public async Task Respect_with_bypass_naming_a_Ferret_only_filter_still_hydrates()
    {
        await using var sp = await BuildAsync(null);
        using var scope = sp.CreateScope();

        var r = await SearchAsync(scope, "NoSuchEfFilter");

        r.Items.Should().HaveCount(3).And.OnlyContain(d => d.DeletedAt == null && !d.Archived);
        r.TotalCount.Should().Be(4);
    }

    [Fact]
    public async Task Ignore_warns_for_unmatched_named_filter()
    {
        var logs = new CaptureProvider();
        await using var sp = await BuildAsync(QueryFilterMode.Ignore, logs);
        using var scope = sp.CreateScope();

        await SearchAsync(scope);
        await SearchAsync(scope);

        var warnings = logs.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle().Which.Message.Should().Contain("Archived");
    }
}
