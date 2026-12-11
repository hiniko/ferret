namespace Ferret.Abstractions.Models;

/// <summary>
/// A fault a request can cause: a malformed or disallowed wire value. Consumers map it to HTTP 400.
/// Server misconfiguration stays <see cref="InvalidOperationException"/>.
/// </summary>
public class FerretQueryException : ArgumentException
{
    public FerretQueryException(string? field, string reason)
        : this(field, reason, null)
    {
    }

    public FerretQueryException(string? field, string reason, string? propertyName, Exception? innerException = null)
        : base(field is null ? reason : $"{field}: {reason}", innerException)
    {
        Field = field;
        Reason = reason;
        PropertyName = propertyName;
    }

    /// <summary>
    /// The offending field as the caller sent it (a query parameter, or a filter/sort field in the wire
    /// spelling the app's field-name mapping produces), if one applies.
    /// </summary>
    public string? Field { get; }

    /// <summary>
    /// The entity property <see cref="Field"/> maps to, when the engine reported it by property name
    /// and <see cref="Field"/> was translated back to the wire spelling. Null otherwise.
    /// </summary>
    public string? PropertyName { get; }

    public string Reason { get; }
}
