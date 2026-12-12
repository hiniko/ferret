namespace Ferret.Abstractions.Models;

public sealed class InvalidCursorException : FerretQueryException
{
    public InvalidCursorException(string message)
        : this(message, "cursor") { }

    /// <param name="message">Caller-safe text.</param>
    /// <param name="parameter">The parameter that carried the cursor: <c>after</c> or <c>before</c>.</param>
    public InvalidCursorException(string message, string parameter)
        : base(new FerretFault(parameter, null, FerretFaultKind.InvalidCursor, null, message)) { }

    // The bare text, no "after: " prefix; Field carries the parameter.
    public override string Message => Reason;
}
