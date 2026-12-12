using System.Text.Json;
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

    /// <summary>
    /// The fault in the caller's spelling. PropertyName set means the engine already translated the
    /// field; a <see cref="FerretWireFieldException"/> never held anything else.
    /// </summary>
    public static FerretFault WireFault(FerretQueryException ex, IFerretFieldNameResolver? names)
        => ex.Fault.Field is not { } field || ex is FerretWireFieldException || ex.PropertyName is not null || names is null || Parameters.Contains(field)
            ? ex.Fault
            : ex.Fault with { Field = names.ToWire(field) };

    /// <summary>
    /// The registered <see cref="IFerretFaultHandler"/>'s replacement for <paramref name="ex"/>, or null to
    /// write the default ProblemDetails. A fault the engine already offered to the handler is not offered again.
    /// </summary>
    public static Exception? Replacement(IServiceProvider services, FerretQueryException ex, FerretFault fault)
    {
        if (ex.Handled || services.GetService(typeof(IFerretFaultHandler)) is not IFerretFaultHandler handler) return null;
        ex.Handled = true;
        return handler.Handle(fault);
    }

    public static string Detail(FerretFault fault)
        => FerretQueryException.FieldOrParameter(fault) is { } field ? $"{field}: {fault.Message}" : fault.Message;

    /// <summary>The ProblemDetails extensions: <c>field</c>, <c>parameter</c> and <c>kind</c>, all wire terms.</summary>
    public static Dictionary<string, object?> Extensions(FerretFault fault) => new()
    {
        ["field"] = FerretQueryException.FieldOrParameter(fault),
        ["parameter"] = fault.Parameter.Length == 0 ? null : fault.Parameter,
        ["kind"] = JsonNamingPolicy.CamelCase.ConvertName(fault.Kind.ToString()),
    };

    public static IResult ToResult(HttpContext httpContext, FerretQueryException ex)
    {
        var names = httpContext.RequestServices.GetService(typeof(IFerretFieldNameResolver)) as IFerretFieldNameResolver;
        var fault = WireFault(ex, names);
        if (Replacement(httpContext.RequestServices, ex, fault) is { } replacement) throw replacement;
        return Results.Problem(
            detail: Detail(fault),
            statusCode: StatusCodes.Status400BadRequest,
            title: Title,
            extensions: Extensions(fault));
    }
}
