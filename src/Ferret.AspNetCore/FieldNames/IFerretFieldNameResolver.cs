namespace Ferret.AspNetCore.FieldNames;

/// <summary>
/// Maps CLR property names to the names clients use on the wire (filter, sort and fields parameters).
/// </summary>
public interface IFerretFieldNameResolver
{
    string ToWire(string propertyName);
}
