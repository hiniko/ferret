using Ferret.AspNetCore.FieldNames;

namespace Ferret.AspNetCore.Binding;

/// <summary>
/// Pure parse rules for compact filter/sort query parameters, shared by MVC and minimal-API binders.
/// Filter wire format: <c>field:op:value</c>. Sort wire format: <c>field</c> or <c>field:direction</c>.
/// </summary>
public static class ClauseParsing
{
    public static IReadOnlyList<FilterClause> ParseFilters(IEnumerable<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var clauses = new List<FilterClause>();
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var parts = raw.Split(':', 3);
            if (parts.Length < 2)
                throw new FerretQueryException(new FerretFault("filter", null, FerretFaultKind.Malformed, raw,
                    $"'{raw}' must be field:operator:value"));

            var op = parts[1].ToLowerInvariant() switch
            {
                "eq" => FilterOperator.Equals,
                "neq" => FilterOperator.NotEquals,
                "contains" => FilterOperator.Contains,
                "gt" => FilterOperator.GreaterThan,
                "gte" => FilterOperator.GreaterThanOrEqual,
                "lt" => FilterOperator.LessThan,
                "lte" => FilterOperator.LessThanOrEqual,
                "in" => FilterOperator.In,
                "isnull" => FilterOperator.IsNull,
                "notnull" => FilterOperator.NotNull,
                _ => (FilterOperator?)null,
            };
            if (op is null)
                throw new FerretWireFieldException(new FerretFault("filter", parts[0], FerretFaultKind.UnknownOperator, parts[1],
                    $"unknown filter operator '{parts[1]}'"));

            // Value-less operators accept "field:isnull" (2 parts) or "field:isnull:" (3 parts, ignored value).
            var valueless = op is FilterOperator.IsNull or FilterOperator.NotNull;
            if (parts.Length != 3 && !valueless)
                throw new FerretWireFieldException(new FerretFault("filter", parts[0], FerretFaultKind.Malformed, raw,
                    $"operator '{parts[1]}' requires a value (field:operator:value)"));

            clauses.Add(new FilterClause { Field = parts[0], Operator = op.Value, Value = valueless ? "" : parts[2] });
        }

        return clauses;
    }

    public static IReadOnlyList<SortClause> ParseSorts(IEnumerable<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var clauses = new List<SortClause>();
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var parts = raw.Split(':', 2);
            var field = parts[0];
            var dir = parts.Length == 1 || parts[1].Equals("asc", StringComparison.OrdinalIgnoreCase)
                ? SortDirection.Ascending
                : parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase)
                    ? SortDirection.Descending
                    : throw new FerretWireFieldException(new FerretFault("sort", field, FerretFaultKind.InvalidValue, parts[1],
                        $"unknown sort direction '{parts[1]}' (use asc or desc)"));
            clauses.Add(new SortClause { Field = field, Direction = dir });
        }

        return clauses;
    }
}
