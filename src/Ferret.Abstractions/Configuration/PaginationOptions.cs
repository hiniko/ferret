namespace Ferret.Abstractions.Configuration;

public sealed class PaginationOptions
{
    public int DefaultLimit { get; set; } = 25;
    public int MaxLimit { get; set; } = 100;

    /// <summary>How offset pages are numbered. Default <see cref="Configuration.PageNumbering.OneBased"/>.</summary>
    public PageNumbering PageNumbering { get; set; } = PageNumbering.OneBased;
}
