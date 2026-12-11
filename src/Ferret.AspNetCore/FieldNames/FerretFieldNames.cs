using System.Text.Json;

namespace Ferret.AspNetCore.FieldNames;

public static class FerretFieldNames
{
    /// <summary>Wire names equal CLR property names (the default).</summary>
    public static IFerretFieldNameResolver Identity { get; } = new Resolver(static n => n);

    /// <summary>Wire names are <see cref="JsonNamingPolicy.SnakeCaseLower"/> of the property name.</summary>
    public static IFerretFieldNameResolver SnakeCase { get; } = new Resolver(JsonNamingPolicy.SnakeCaseLower.ConvertName);

    private sealed class Resolver(Func<string, string> convert) : IFerretFieldNameResolver
    {
        public string ToWire(string propertyName) => convert(propertyName);
    }
}
