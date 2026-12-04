namespace Ferret.Core.Configuration;

/// <summary>How a soft-delete property marks a live row.</summary>
public enum SoftDeleteKind
{
    /// <summary>Live rows have a NULL timestamp (<c>DeletedAt IS NULL</c>).</summary>
    NullTimestamp,

    /// <summary>Live rows have a false flag (<c>IsDeleted = false</c>).</summary>
    FalseFlag,
}
