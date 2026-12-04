using Ferret.Abstractions.Models;

namespace Ferret.Abstractions.Attributes;

/// <summary>
/// Declares a base filter clause on an entity. Clauses sharing a <see cref="Name"/> on one
/// class form a single named base filter.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class BaseFilterAttribute(string name, string property, FilterOperator op) : Attribute
{
    public string Name { get; } = name;
    public string Property { get; } = property;
    public FilterOperator Operator { get; } = op;
    public string Value { get; init; } = "";
}
