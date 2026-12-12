using Ferret.Core.DependencyInjection;
using Ferret.Core.Engine;
using Ferret.EntityFrameworkCore.DependencyInjection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferret.EntityFrameworkCore.Tests;

public sealed class EfNullabilityTests
{
    [SearchableEntity]
    public sealed class Doc
    {
        public Guid Id { get; init; }
        [Sortable(Nulls = Nulls.First)] public string? Title { get; init; }
        [Sortable] public string Note { get; init; } = "";
        [Sortable] public int? Score { get; init; }
    }

    private sealed class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Doc>().Property(d => d.Title).IsRequired();
            b.Entity<Doc>().Property(d => d.Note).IsRequired(false);
        }
    }

    private static EntityModel Model()
    {
        var services = new ServiceCollection();
        services.AddFerret(o => o.ScanAssembly(typeof(Doc).Assembly));
        services.AddDbContext<Ctx>(o => o.UseNpgsql("Host=localhost"));
        services.AddFerretEntityFrameworkCore<Ctx>();
        using var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<EntityRegistry>().Get<Doc>();
    }

    [Fact] public void IsRequired_on_a_nullable_reference_makes_it_non_null() => Model().NullableSortable.Should().NotContainKey("Title");
    [Fact] public void EF_optional_beats_a_non_null_declaration() => Model().NullableSortable.Should().ContainKey("Note");
    [Fact] public void Unconfigured_nullable_value_type_stays_nullable() => Model().NullableSortable.Should().ContainKey("Score");

    [Fact] public void Nulls_on_an_EF_required_column_is_ignored() => Model().NullableSortable.Should().NotContainKey("Title");
}
