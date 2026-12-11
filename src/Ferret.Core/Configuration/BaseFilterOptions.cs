namespace Ferret.Core.Configuration;

/// <summary>App-wide base-filter configuration, exposed as <see cref="FerretOptions.BaseFilters"/>.</summary>
public sealed class BaseFilterOptions
{
    private readonly HashSet<string> _disabled = new(StringComparer.Ordinal);

    internal (string Property, SoftDeleteKind Kind, string Name)? SoftDeleteConvention { get; private set; }

    /// <summary>Base-filter names switched off app-wide.</summary>
    public IReadOnlySet<string> Disabled => _disabled;

    /// <summary>
    /// Applies a soft-delete filter to every entity with a public instance property named
    /// <paramref name="property"/>. Entities without it are untouched.
    /// </summary>
    public BaseFilterOptions SoftDelete(string property, SoftDeleteKind kind, string name = "SoftDelete")
    {
        if (string.IsNullOrWhiteSpace(property)) throw new ArgumentException("Property must not be blank.", nameof(property));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name must not be blank.", nameof(name));
        SoftDeleteConvention = (property, kind, name);
        return this;
    }

    /// <summary>Switches off every base filter with this ordinal name, app-wide.</summary>
    public BaseFilterOptions Disable(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _disabled.Add(name);
        return this;
    }
}
