namespace Ferret.Abstractions.Models;

public sealed class InvalidCursorException : FerretQueryException
{
    public InvalidCursorException(string message) : base("cursor", message) { }

    // The bare text, no "cursor: " prefix; Field carries "cursor".
    public override string Message => Reason;
}
