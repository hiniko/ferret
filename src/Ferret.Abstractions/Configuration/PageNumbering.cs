namespace Ferret.Abstractions.Configuration;

/// <summary>How offset page numbers are counted. The numeric value is the number of the first page.</summary>
public enum PageNumbering
{
    /// <summary>The first page is 0.</summary>
    ZeroBased = 0,

    /// <summary>The first page is 1. The default.</summary>
    OneBased = 1,
}
