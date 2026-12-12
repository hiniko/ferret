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
    /// The fault in the caller's spelling. WireSpelled means the engine already spelled the field as the
    /// caller sent it; a <see cref="FerretWireFieldException"/> never held anything else.
    /// </summary>
    public static FerretFault WireFault(FerretQueryException ex, IFerretFieldNameResolver? names)
        => ex.Fault.Field is not { } field || ex is FerretWireFieldException || ex.WireSpelled || ex.PropertyName is not null || names is null || Parameters.Contains(field)
            ? ex.Fault
            : ex.Fault with { Field = names.ToWire(field) };

    /// <summary>
    /// Offers the fault to the registered <see cref="IFerretFaultHandler"/>, once: a fault the engine already
    /// offered is not offered again. Returns the fault to write as ProblemDetails (the handler may reword it
    /// by returning a <see cref="FerretQueryException"/>), or throws the handler's other exception.
    /// </summary>
    public static FerretFault Handle(IServiceProvider services, FerretQueryException ex, FerretFault fault)
    {
        if (ex.Handled || services.GetService(typeof(IFerretFaultHandler)) is not IFerretFaultHandler handler) return fault;
        ex.Handled = true;
        return handler.Handle(fault) switch
        {
            null => fault,
            FerretQueryException reworded => reworded.Fault,
            var replacement => throw replacement,
        };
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
        var fault = Handle(httpContext.RequestServices, ex, WireFault(ex, names));
        return Results.Problem(
            detail: Detail(fault),
            statusCode: StatusCodes.Status400BadRequest,
            title: Title,
            extensions: Extensions(fault));
    }
}
