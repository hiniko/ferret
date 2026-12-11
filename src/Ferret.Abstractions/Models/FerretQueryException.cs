namespace Ferret.Abstractions.Models;

/// <summary>
/// A fault a request can cause: a malformed or disallowed wire value. Consumers map it to HTTP 400.
/// Server misconfiguration stays <see cref="InvalidOperationException"/>.
/// </summary>
public class FerretQueryException : ArgumentException
{
    public FerretQueryException(string? field, string reason)
        : base(field is null ? reason : $"{field}: {reason}")
    {
        Field = field;
        Reason = reason;
    }

    /// <summary>The offending wire field (query parameter or filter/sort field), if one applies.</summary>
    public string? Field { get; }

    public string Reason { get; }
}
