using Ferret.Abstractions.Configuration;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore.FieldNames;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Ferret.AspNetCore;

/// <summary>
/// Describes MVC actions taking <see cref="OffsetApiQuery"/>, <see cref="CursorApiQuery"/> or
/// <see cref="MultiSearchApiQuery"/> exactly as <c>MapFerret</c> describes its endpoints: same query
/// parameters and descriptions, wire field names from the app's resolver. The entity type for the
/// filter/sort field lists comes from the action's <see cref="OffsetResult{T}"/> /
/// <see cref="CursorResult{T}"/> response type. <c>AddFerretMvcBinding</c> registers it for every
/// OpenAPI document; add it by hand only when you build <c>OpenApiOptions</c> yourself.
/// </summary>
public sealed class FerretMvcOpenApiOperationTransformer : IOpenApiOperationTransformer
{
    private static readonly Type[] FerretQueryTypes =
        [typeof(OffsetApiQuery), typeof(CursorApiQuery), typeof(MultiSearchApiQuery)];

    public async Task TransformAsync(
        OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        var parameterTypes = (context.Description.ActionDescriptor as ControllerActionDescriptor)?
            .Parameters.Select(p => p.ParameterType).ToArray() ?? [];

        var cursor = parameterTypes.Contains(typeof(CursorApiQuery));
        var multi = parameterTypes.Contains(typeof(MultiSearchApiQuery));
        if (!cursor && !multi && !parameterTypes.Contains(typeof(OffsetApiQuery)))
        {
            return;
        }

        // An action that takes both query types, or declares both result types, serves either page shape.
        var entity = EntityOf(context);
        var dual = !multi && ((cursor && parameterTypes.Contains(typeof(OffsetApiQuery))) || DeclaresBothResults(context));

        // Drop what ApiExplorer made of the Ferret query parameter (names only, no descriptions);
        // a same-named parameter from anywhere else is left alone.
        var owned = context.Description.ParameterDescriptions
            .Where(d => d.ParameterDescriptor?.ParameterType is { } t && FerretQueryTypes.Contains(t))
            .Select(d => d.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (operation.Parameters is { } existing)
        {
            for (var i = existing.Count - 1; i >= 0; i--)
            {
                if (existing[i].In == ParameterLocation.Query && owned.Contains(existing[i].Name!))
                {
                    existing.RemoveAt(i);
                }
            }
        }

        if (multi)
        {
            MultiSearchEndpointRouteBuilderExtensions.DescribeParameters(operation);
            return;
        }

        var services = context.ApplicationServices;
        FerretEndpointRouteBuilderExtensions.DescribeParameters(
            operation, cursor, entity,
            services.GetService<IFerretFieldNameResolver>() ?? FerretFieldNames.Identity,
            services.GetService<IOptions<PaginationOptions>>()?.Value.PageNumbering ?? PageNumbering.OneBased,
            dual);

        if (dual && entity is not null
            && operation.Responses?.TryGetValue("200", out var ok) == true
            && ok.Content?.ContainsKey("application/json") == true)
        {
            ok.Content["application/json"] = new OpenApiMediaType { Schema = new OpenApiSchema
            {
                OneOf =
                [
                    await ResultRef(context, typeof(OffsetResult<>), entity, cancellationToken),
                    await ResultRef(context, typeof(CursorResult<>), entity, cancellationToken),
                ],
            } };
        }
    }

    // Registered under components/schemas (same "OffsetResultOfX" id the generator uses for a declared
    // result type) so the oneOf holds $refs, not inlined copies.
    private static async Task<IOpenApiSchema> ResultRef(
        OpenApiOperationTransformerContext context, Type definition, Type entity, CancellationToken ct)
    {
        var type = definition.MakeGenericType(entity);
        var schema = await context.GetOrCreateSchemaAsync(type, null, ct);
        var name = $"{definition.Name[..^2]}Of{entity.Name}";
        var document = context.Document!;
        document.Components ??= new OpenApiComponents();
        document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        document.Components.Schemas.TryAdd(name, schema);
        return new OpenApiSchemaReference(name, document);
    }

    private static bool DeclaresBothResults(OpenApiOperationTransformerContext context)
    {
        var types = context.Description.SupportedResponseTypes.Select(r => r.Type).ToArray();
        return types.Any(t => IsResult(t, typeof(OffsetResult<>))) && types.Any(t => IsResult(t, typeof(CursorResult<>)));
    }

    private static bool IsResult(Type? t, Type definition)
        => t is { IsGenericType: true } && t.GetGenericTypeDefinition() == definition;

    private static Type? EntityOf(OpenApiOperationTransformerContext context)
        => context.Description.SupportedResponseTypes
            .Select(r => r.Type)
            .FirstOrDefault(t => t is { IsGenericType: true }
                && (t.GetGenericTypeDefinition() == typeof(OffsetResult<>)
                    || t.GetGenericTypeDefinition() == typeof(CursorResult<>)))?
            .GetGenericArguments()[0];
}
