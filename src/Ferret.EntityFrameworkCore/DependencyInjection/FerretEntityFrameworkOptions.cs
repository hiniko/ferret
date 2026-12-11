namespace Ferret.EntityFrameworkCore.DependencyInjection;

public sealed class FerretEntityFrameworkOptions
{
    /// <summary>Hydration behaviour, including how EF query filters apply.</summary>
    public EfHydrationOptions Hydration { get; } = new();

    internal bool EfModelNamingEnabled { get; private set; }

    /// <summary>
    /// Takes table, schema and column names from the EF model instead of Ferret's naming strategy.
    /// A <c>[SearchableEntity(Table/Schema)]</c> or <c>[SearchColumn]</c> value that disagrees with EF
    /// fails at startup. Covers queries and migrations when the DbContext resolves the registry from DI.
    /// </summary>
    public FerretEntityFrameworkOptions UseEfModelNaming()
    {
        EfModelNamingEnabled = true;
        return this;
    }
}
