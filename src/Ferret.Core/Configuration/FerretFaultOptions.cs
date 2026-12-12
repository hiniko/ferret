namespace Ferret.Core.Configuration;

/// <summary>Caller-input fault handling: <c>AddFerret(o =&gt; o.Faults.Use&lt;T&gt;())</c>.</summary>
public sealed class FerretFaultOptions
{
    internal Type? HandlerType { get; private set; }

    /// <summary>
    /// Registers <typeparamref name="T"/> (a singleton, resolved from DI) as the
    /// <see cref="IFerretFaultHandler"/> for every caller-input fault. The last call wins.
    /// </summary>
    public FerretFaultOptions Use<T>() where T : class, IFerretFaultHandler
    {
        HandlerType = typeof(T);
        return this;
    }
}
