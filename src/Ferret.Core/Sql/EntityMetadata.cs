
namespace Ferret.Core.Sql;

internal sealed class EntityMetadata
{
    public required string TableName { get; init; }
    public string? Schema { get; init; }
    public required IReadOnlyList<KeyPart> Key { get; init; }
    public bool IsComposite => Key.Count > 1;
    public string IdColumnName => Key[0].ColumnName;
    public string KeyPropertyName => Key[0].PropertyName;
    public required string QuotedTable { get; init; }
    public required IReadOnlyDictionary<string, string> ColumnByPropertyName { get; init; }
    public required IReadOnlyDictionary<string, Type> ClrTypeByPropertyName { get; init; }
    public required IReadOnlyDictionary<string, FilterableAttribute> Filterable { get; init; }
    public required IReadOnlySet<string> Sortable { get; init; }
    public IReadOnlyDictionary<string, Nulls> NullableSortable { get; init; }
        = new Dictionary<string, Nulls>(StringComparer.Ordinal);
    public required ISqlDialect Dialect { get; init; }
    /// <summary>The entity CLR type, for nullability annotations; null (hand-built metadata) treats every reference type as nullable.</summary>
    public Type? EntityType { get; init; }

    public static EntityMetadata From(EntityModel model, ISqlDialect dialect) => new()
    {
        TableName = model.TableName,
        Schema = model.Schema,
        Key = [.. model.Key],
        QuotedTable = model.QuotedTable(dialect),
        ColumnByPropertyName = model.ColumnByPropertyName,
        ClrTypeByPropertyName = model.ClrTypeByPropertyName,
        Filterable = model.Filterable,
        Sortable = model.Sortable,
        NullableSortable = model.NullableSortable,
        Dialect = dialect,
        EntityType = model.ClrType,
    };
}
