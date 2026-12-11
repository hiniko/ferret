namespace Ferret.Abstractions.Models;

public sealed record OffsetResult<T>
{
    public required IReadOnlyList<T> Items { get; init; }
    public int Limit { get; init; }
    /// <summary>Page number, in the app's <see cref="Configuration.PageNumbering"/> (default 1-based).</summary>
    public int Page { get; init; }
    /// <summary>
    /// Total matching rows. Null unless <c>PagedQuery.RequestTotalCount</c> was set on a listing,
    /// full-text or trigram query; vector and hybrid search never count.
    /// </summary>
    public int? TotalCount { get; init; }
    public bool HasMore { get; init; }
    public bool HasPrev { get; init; }
}
