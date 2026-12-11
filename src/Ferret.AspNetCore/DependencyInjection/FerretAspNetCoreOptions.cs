using Ferret.AspNetCore.FieldNames;

namespace Ferret.AspNetCore.DependencyInjection;

public sealed class FerretAspNetCoreOptions
{
    internal IFerretFieldNameResolver? FieldNames { get; private set; }

    /// <summary>Clients use snake_case field names (<c>created_at</c>) in filter, sort and fields.</summary>
    public FerretAspNetCoreOptions UseSnakeCaseFieldNames() => UseFieldNames(FerretFieldNames.SnakeCase);

    public FerretAspNetCoreOptions UseFieldNames(IFerretFieldNameResolver resolver)
    {
        FieldNames = resolver ?? throw new ArgumentNullException(nameof(resolver));
        return this;
    }
}
