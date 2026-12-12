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

        if (dual
            && operation.Responses?.TryGetValue("200", out var ok) == true
            && ok.Content is { Count: > 0 } content
            && (EntityOf(context, typeof(OffsetResult<>)) ?? entity) is { } offsetEntity
            && (EntityOf(context, typeof(CursorResult<>)) ?? entity) is { } cursorEntity)
        {
            var offset = await ResultSchema(context, typeof(OffsetResult<>), offsetEntity, cancellationToken);
            var cursorResult = await ResultSchema(context, typeof(CursorResult<>), cursorEntity, cancellationToken);

            foreach (var media in content.Values.OfType<OpenApiMediaType>())
            {
                // Keep any other declared 200 types; the two result shapes are replaced by the oneOf pair.
                var others = Entries(media.Schema)
                    .Where(e => !SameSchema(e, offset) && !SameSchema(e, cursorResult));
                media.Schema = new OpenApiSchema { OneOf = [offset, cursorResult, .. others] };
            }
        }
    }

    private static IEnumerable<IOpenApiSchema> Entries(IOpenApiSchema? schema)
        => schema switch
        {
            null => [],
            { OneOf: { Count: > 0 } one } => one,
            { AnyOf: { Count: > 0 } any } => any,
            _ => [schema],
        };

    private static bool SameSchema(IOpenApiSchema a, IOpenApiSchema b)
        => ReferenceEquals(a, b)
            || (a is OpenApiSchemaReference ra && b is OpenApiSchemaReference rb
                && string.Equals(ra.Reference.Id, rb.Reference.Id, StringComparison.Ordinal));

    // A $ref to the result schema under the id the generator itself uses (OpenApiOptions.CreateSchemaReferenceId),
    // reusing the generator's registration when present; inlined when the generator would not name it.
    private static async Task<IOpenApiSchema> ResultSchema(
        OpenApiOperationTransformerContext context, Type definition, Type entity, CancellationToken ct)
    {
        var type = definition.MakeGenericType(entity);
        var schema = await context.GetOrCreateSchemaAsync(type, null, ct);
        var services = context.ApplicationServices;
        var typeInfo = services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
            .Value.SerializerOptions.GetTypeInfo(type);
        var id = services.GetRequiredService<IOptionsMonitor<OpenApiOptions>>()
            .Get(context.DocumentName).CreateSchemaReferenceId(typeInfo);
        if (id is null || context.Document is not { } document)
        {
            return schema;
        }

        document.Components ??= new OpenApiComponents();
        document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        document.Components.Schemas.TryAdd(id, schema);
        return new OpenApiSchemaReference(id, document);
    }

    private static bool DeclaresBothResults(OpenApiOperationTransformerContext context)
    {
        var types = context.Description.SupportedResponseTypes.Select(r => r.Type).ToArray();
        return types.Any(t => IsResult(t, typeof(OffsetResult<>))) && types.Any(t => IsResult(t, typeof(CursorResult<>)));
    }

    private static bool IsResult(Type? t, Type definition)
        => t is { IsGenericType: true } && t.GetGenericTypeDefinition() == definition;

    private static Type? EntityOf(OpenApiOperationTransformerContext context, Type? definition = null)
        => context.Description.SupportedResponseTypes
            .Select(r => r.Type)
            .FirstOrDefault(t => t is { IsGenericType: true }
                && (definition is null
                    ? t.GetGenericTypeDefinition() == typeof(OffsetResult<>) || t.GetGenericTypeDefinition() == typeof(CursorResult<>)
                    : t.GetGenericTypeDefinition() == definition))?
            .GetGenericArguments()[0];
}
