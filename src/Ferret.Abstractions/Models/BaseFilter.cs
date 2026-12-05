namespace Ferret.Abstractions.Models;

/// <summary>
/// A named, server-declared restriction applied to every search of an entity (soft delete,
/// tenant scope). Callers cannot widen it; disable it by <paramref name="Name"/> in server code.
/// </summary>
public sealed record BaseFilter(string Name, IReadOnlyList<FilterClause> Clauses);
