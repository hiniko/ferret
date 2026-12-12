using Ferret.Abstractions.Attributes;
using Ferret.Core.Engine;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public sealed class EntityModelBuilderNullabilityTests
{
    public sealed class Item
    {
        public int Id { get; init; }
        [Sortable] public int? Score { get; init; }
        [Sortable(Nulls = Nulls.Last)] public DateTime? ShipBy { get; init; }
        [Sortable(Nulls = Nulls.First)] public string? Label { get; init; }
        [Sortable(Nulls = Nulls.Last)] public string Code { get; init; } = "";
        [Sortable] public int Rank { get; init; }
#nullable disable
        [Sortable] public string Legacy { get; init; }
#nullable restore
    }

    public sealed class KeyedByOblivious
    {
#nullable disable
        [Sortable(Nulls = Nulls.Last)] public string Id { get; init; }
#nullable restore
        [Sortable(Nulls = Nulls.Last)] public string? Name { get; init; }
    }

    private static EntityModel Model() =>
        EntityRegistry.Build([typeof(Item)], new SnakeCaseNamingStrategy()).Get<Item>();

    [Fact] public void Nullable_sortables_carry_their_declared_placement() =>
        Model().NullableSortable.Should().BeEquivalentTo(new Dictionary<string, Nulls>
        {
            ["Score"] = Nulls.Unspecified, ["ShipBy"] = Nulls.Last, ["Label"] = Nulls.First, ["Legacy"] = Nulls.Unspecified,
        });
    [Fact] public void Nulls_on_a_non_null_column_is_ignored() => Model().NullableSortable.Should().NotContainKey("Code");
    [Fact] public void Oblivious_reference_type_counts_as_nullable() => Model().NullableSortable.Should().ContainKey("Legacy");

    [Fact] public void Key_parts_are_never_nullable_sortables()
    {
        var nullable = EntityRegistry.Build([typeof(KeyedByOblivious)], new SnakeCaseNamingStrategy())
            .Get<KeyedByOblivious>().NullableSortable;
        nullable.Should().NotContainKey("Id").And.ContainKey("Name");
    }
}
