using Ferret.Abstractions.Models;

namespace Ferret.Abstractions.Attributes;

/// <summary>
/// Declares a base filter clause on an entity. Clauses sharing a <see cref="Name"/> on one
/// class form a single named base filter.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class BaseFilterAttribute(string name, string property, FilterOperator op) : Attribute
{
    /// <summary>Base-filter name; clauses sharing it form one filter, disabled together.</summary>
    public string Name { get; } = name;
    /// <summary>CLR property the clause tests.</summary>
    public string Property { get; } = property;
    /// <summary>Comparison operator.</summary>
    public FilterOperator Operator { get; } = op;
    /// <summary>Raw value; empty for <c>IsNull</c>/<c>NotNull</c>.</summary>
    public string Value { get; init; } = "";
}
