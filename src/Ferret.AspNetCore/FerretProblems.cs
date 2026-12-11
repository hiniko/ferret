using Ferret.AspNetCore.FieldNames;
using Microsoft.AspNetCore.Http;

namespace Ferret.AspNetCore;

internal static class FerretProblems
{
    // Request parameter names are already wire spellings; a custom resolver must not rewrite them.
    private static readonly HashSet<string> Parameters = new(StringComparer.Ordinal)
    {
        "q", "fields", "filter", "sort", "limit", "page", "count", "after", "before", "cursor", "types",
    };

    public const string Title = "Invalid query";

    public static bool IsParameter(string name) => Parameters.Contains(name);

    // PropertyName set means the engine already translated Field to the wire spelling.
    public static string? WireField(FerretQueryException ex, IFerretFieldNameResolver? names)
        => ex.Field is not { } field || ex is FerretWireFieldException || ex.PropertyName is not null || names is null || Parameters.Contains(field)
            ? ex.Field
            : names.ToWire(field);

    public static string Detail(FerretQueryException ex, IFerretFieldNameResolver? names)
        => WireField(ex, names) is { } field ? $"{field}: {ex.Reason}" : ex.Reason;

    public static IResult ToResult(HttpContext httpContext, FerretQueryException ex)
    {
        var names = httpContext.RequestServices.GetService(typeof(IFerretFieldNameResolver)) as IFerretFieldNameResolver;
        return Results.Problem(
            detail: Detail(ex, names),
            statusCode: StatusCodes.Status400BadRequest,
            title: Title,
            extensions: new Dictionary<string, object?> { ["field"] = WireField(ex, names) });
    }
}
