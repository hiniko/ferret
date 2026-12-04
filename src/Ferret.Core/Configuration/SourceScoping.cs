namespace Ferret.Core.Configuration;

/// <summary>
/// Whether full-text and vector search resolve candidates through the source table when no
/// filter is present. Set with <see cref="FerretOptions.UseSourceScoping"/>.
/// </summary>
public enum SourceScoping
{
    /// <summary>
    /// Default. Every full-text and vector search joins the source table before ranking,
    /// counting and paging, so Postgres row-level security and filters bound the results.
    /// </summary>
    Always = 0,

    /// <summary>
    /// Join the source table only when a filter is present; otherwise rank the side table
    /// alone. Faster, but row-level security on the source table does not apply to totals or
    /// pages. For apps with no RLS and no base filters.
    /// </summary>
    WhenFiltered = 1,
}
