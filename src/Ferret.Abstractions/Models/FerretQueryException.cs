namespace Ferret.Abstractions.Models;

/// <summary>
/// A fault a request can cause: a malformed or disallowed wire value. Consumers map it to HTTP 400.
/// Server misconfiguration stays <see cref="InvalidOperationException"/>. The message speaks wire terms
/// only; <see cref="Fault"/> carries the same detail structured.
/// </summary>
public class FerretQueryException : ArgumentException
{
    /// <summary>An unclassified fault (<see cref="FerretFaultKind.Other"/>, empty <see cref="Parameter"/>) on <paramref name="field"/>.</summary>
    public FerretQueryException(string? field, string reason)
        : this(new FerretFault("", field, FerretFaultKind.Other, null, reason))
    {
    }

    public FerretQueryException(FerretFault fault)
        : this(fault, null)
    {
    }

    public FerretQueryException(FerretFault fault, Exception? innerException)
        : base(Compose(fault ?? throw new ArgumentNullException(nameof(fault))), innerException)
    {
        Fault = fault;
    }

    /// <summary>The structured fault: parameter, field, kind, value and caller-safe message.</summary>
    public FerretFault Fault { get; }

    /// <summary>The query parameter at fault (<see cref="FerretFault.Parameter"/>); empty when unknown.</summary>
    public string Parameter => Fault.Parameter;

    /// <summary>What went wrong (<see cref="FerretFault.Kind"/>).</summary>
    public FerretFaultKind Kind => Fault.Kind;

    /// <summary>
    /// The offending field as the caller sent it (a filter/sort field in the wire spelling the app's
    /// field-name mapping produces), or the query parameter when the fault is about the parameter.
    /// </summary>
    public string? Field => FieldOrParameter(Fault);

    /// <summary>
    /// The entity property <see cref="Field"/> maps to, when the engine reported it by property name
    /// and <see cref="Field"/> was translated back to the wire spelling. Null otherwise. Never sent to callers.
    /// </summary>
    public string? PropertyName { get; init; }

    /// <summary>The message without the field prefix (<see cref="FerretFault.Message"/>).</summary>
    public string Reason => Fault.Message;

    // Set once an IFerretFaultHandler has seen this fault, so a later boundary does not ask again.
    internal bool Handled { get; set; }

    internal static string? FieldOrParameter(FerretFault fault)
        => fault.Field ?? (fault.Parameter.Length == 0 ? null : fault.Parameter);

    internal static string Compose(FerretFault fault)
        => FieldOrParameter(fault) is { } field ? $"{field}: {fault.Message}" : fault.Message;
}
