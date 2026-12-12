namespace Ferret.Abstractions.Models;

/// <summary>
/// A caller-input fault, in wire terms only: no table, schema or CLR names. Backs
/// <see cref="FerretQueryException"/> and is what an <see cref="IFerretFaultHandler"/> receives.
/// </summary>
/// <param name="Parameter">The query parameter at fault (<c>filter</c>, <c>sort</c>, <c>fields</c>,
/// <c>q</c>, <c>limit</c>, <c>page</c>, <c>after</c>, <c>before</c>, <c>count</c>, <c>types</c>);
/// empty when unknown.</param>
/// <param name="Field">The filter, sort or search field as the caller spelled it, when the fault is about
/// one field; null for a fault about the parameter as a whole.</param>
/// <param name="Kind">What went wrong.</param>
/// <param name="Value">The offending raw value the caller sent, when there is one.</param>
/// <param name="Message">Ferret's default caller-safe text, without the field prefix
/// (the exception message adds it).</param>
public sealed record FerretFault(string Parameter, string? Field, FerretFaultKind Kind, string? Value, string Message);

/// <summary>The kind of a <see cref="FerretFault"/>.</summary>
public enum FerretFaultKind
{
    /// <summary>Not classified: an exception built without a fault, e.g. by application code.</summary>
    Other = 0,
    /// <summary>A filter or sort names a field the resource does not have.</summary>
    UnknownField,
    /// <summary>The field exists but cannot be filtered on.</summary>
    NotFilterable,
    /// <summary>The field exists but cannot be sorted on.</summary>
    NotSortable,
    /// <summary>The resource, or the named <c>fields</c> entry, does not support search.</summary>
    NotSearchable,
    /// <summary>The filter operator is not one Ferret knows.</summary>
    UnknownOperator,
    /// <summary>The filter operator is known but not allowed on this field.</summary>
    OperatorNotAllowed,
    /// <summary>A value does not parse as the field's or parameter's type, or is not an allowed value.</summary>
    InvalidValue,
    /// <summary>A filter or sort clause is not in the <c>field:operator:value</c> / <c>field:direction</c> shape.</summary>
    Malformed,
    /// <summary>A number is outside the allowed range (<c>limit</c>, <c>page</c>).</summary>
    OutOfRange,
    /// <summary>A required parameter is missing or blank.</summary>
    Required,
    /// <summary>A single-valued parameter was given more than once.</summary>
    RepeatedParameter,
    /// <summary>Parameters that exclude each other were given together (<c>after</c> and <c>before</c>).</summary>
    ConflictingParameters,
    /// <summary>The cursor is malformed, stale for the current query, or past the allowed depth.</summary>
    InvalidCursor,
    /// <summary>The field is sortable but cannot order a cursor page: it may hold NULL and declares no <c>Nulls</c>, or it is a second nullable column.</summary>
    NotCursorSortable = 14,
}

/// <summary>
/// Maps Ferret's caller-input faults into the application's own error shape. Register with
/// <c>AddFerret(o =&gt; o.Faults.Use&lt;T&gt;())</c>. Called once per fault, where Ferret's search entry
/// points and its ASP.NET Core ProblemDetails mapping surface a <see cref="FerretQueryException"/>.
/// </summary>
public interface IFerretFaultHandler
{
    /// <summary>
    /// Returns the exception to throw instead of Ferret's, or null to keep the default behaviour
    /// (the ProblemDetails 400 for HTTP, <see cref="FerretQueryException"/> otherwise).
    /// </summary>
    Exception? Handle(FerretFault fault);
}
