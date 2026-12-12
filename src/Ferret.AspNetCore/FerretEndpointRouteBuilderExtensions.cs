using Ferret.Abstractions.Configuration;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore.Binding;
using Ferret.AspNetCore.FieldNames;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Ferret.AspNetCore;

public static class FerretEndpointRouteBuilderExtensions
{
    public static RouteHandlerBuilder MapFerret<T, TKey>(this IEndpointRouteBuilder endpoints, string pattern)
        where T : class
        where TKey : notnull
        => endpoints.MapFerret<T, TKey>(pattern, configure: null);

    public static RouteHandlerBuilder MapFerret<T, TKey>(
        this IEndpointRouteBuilder endpoints,
        string pattern,
        Action<FerretEndpointOptions>? configure)
        where T : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var options = new FerretEndpointOptions();
        configure?.Invoke(options);

        var cursor = options.Pagination == FerretEndpointPaginationMode.Cursor;
        var builder = cursor
            ? MapCursor<T, TKey>(endpoints, pattern)
            : MapOffset<T, TKey>(endpoints, pattern);

        if (options.DefaultLimit is not null || options.MaxLimit is not null)
        {
            builder.WithMetadata(new PaginationLimitsAttribute
            {
                Default = options.DefaultLimit ?? 25,
                Max = options.MaxLimit ?? 100,
            });
        }

        builder
            .WithName(options.Name ?? $"Ferret_{typeof(T).Name}")
            .WithTags(options.Tag ?? "Ferret")
            .WithSummary(options.Summary ?? $"Query {typeof(T).Name} with paging, filtering and sorting.")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        if (cursor)
        {
            builder.Produces<CursorResult<T>>(StatusCodes.Status200OK);
        }
        else
        {
            builder.Produces<OffsetResult<T>>(StatusCodes.Status200OK);
        }

        if (HasOpenApiServices(endpoints.ServiceProvider))
        {
            builder.AddOpenApiOperationTransformer((operation, context, ct) =>
            {
                DescribeParameters(
                    operation, cursor, typeof(T),
                    context.ApplicationServices.GetService<IFerretFieldNameResolver>() ?? FerretFieldNames.Identity,
                    context.ApplicationServices.GetService<IOptions<PaginationOptions>>()?.Value.PageNumbering
                        ?? PageNumbering.OneBased);
                return Task.CompletedTask;
            });
        }

        return builder;
    }

    private static IFerretFieldNameResolver FieldNamesOf(HttpContext httpContext)
        => httpContext.RequestServices.GetService<IFerretFieldNameResolver>() ?? FerretFieldNames.Identity;

    private static bool HasOpenApiServices(IServiceProvider services)
        => services.GetService<IConfigureOptions<OpenApiOptions>>() is not null;

    // Shared with the MVC transformer. entity is null when the action's result type is unknown.
    internal static OpenApiOperation DescribeParameters(
        OpenApiOperation operation, bool cursor, Type? entity, IFerretFieldNameResolver names, PageNumbering numbering,
        bool both = false)
    {
        operation.Parameters ??= new List<IOpenApiParameter>();

        AddQueryParameter(operation, "q", "Full-text search term.", JsonSchemaType.String);
        AddQueryParameter(operation, "fields", "Comma-separated list of fields to search.", JsonSchemaType.Array);
        AddQueryParameter(operation, "filter", "Filter clause in field:operator:value form. Repeatable." + Fields(entity, names, typeof(FilterableAttribute)), JsonSchemaType.Array);
        AddQueryParameter(operation, "sort", "Sort clause in field:direction form. Repeatable." + Fields(entity, names, typeof(SortableAttribute)), JsonSchemaType.Array);
        AddQueryParameter(operation, "limit", "Maximum number of items to return.", JsonSchemaType.Integer);

        // both: one action serves either shape; say which parameters select which.
        var offsetNote = both ? " Offset paging only." : "";
        var cursorNote = both ? " Cursor paging only." : "";

        if (cursor || both)
        {
            AddQueryParameter(operation, "after", "Cursor token to page forward from." + cursorNote, JsonSchemaType.String);
            AddQueryParameter(operation, "before", "Cursor token to page backward from." + cursorNote, JsonSchemaType.String);
        }
        if (!cursor || both)
        {
            AddQueryParameter(operation, "page", (numbering == PageNumbering.ZeroBased ? "0-based page number." : "1-based page number.") + offsetNote, JsonSchemaType.Integer);
            AddQueryParameter(operation, "count", "Set to true to compute the total count. Off by default; vector and hybrid search never count (the total is null)." + offsetNote, JsonSchemaType.Boolean);
        }

        return operation;
    }

    private static string Fields(Type? entity, IFerretFieldNameResolver names, Type attribute)
    {
        if (entity is null) return "";
        var wire = entity.GetProperties()
            .Where(p => p.IsDefined(attribute, inherit: false))
            .Select(p => names.ToWire(p.Name))
            .ToArray();
        return wire.Length == 0 ? "" : $" Fields: {string.Join(", ", wire)}.";
    }

    internal static void AddQueryParameter(
        OpenApiOperation operation, string name, string description, JsonSchemaType type)
    {
        if (operation.Parameters!.Any(p => string.Equals(p.Name, name, StringComparison.Ordinal)))
        {
            return;
        }

        operation.Parameters!.Add(new OpenApiParameter
        {
            Name = name,
            In = ParameterLocation.Query,
            Required = false,
            Description = description,
            Schema = type == JsonSchemaType.Array
                ? new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String } }
                : new OpenApiSchema { Type = type },
        });
    }

    private static RouteHandlerBuilder MapOffset<T, TKey>(IEndpointRouteBuilder endpoints, string pattern)
        where T : class
        where TKey : notnull
    {
        return endpoints.MapGet(pattern, async (HttpContext httpContext, CancellationToken ct) =>
        {
            try
            {
                var apiQuery = QueryStringQueryBinder.BindOffset(httpContext.Request.Query, FieldNamesOf(httpContext));
                var defaults = httpContext.RequestServices.GetRequiredService<PaginationDefaultsResolver>().Resolve(httpContext);
                var query = apiQuery.ToPagedQuery<T, TKey>(defaults);

                var service = httpContext.RequestServices.GetRequiredService<IFerretQueryService>();
                return Results.Ok(await service.SearchOffsetAsync(query, ct));
            }
            catch (FerretQueryException ex)
            {
                return FerretProblems.ToResult(httpContext, ex);
            }
        });
    }

    private static RouteHandlerBuilder MapCursor<T, TKey>(IEndpointRouteBuilder endpoints, string pattern)
        where T : class
        where TKey : notnull
    {
        return endpoints.MapGet(pattern, async (HttpContext httpContext, CancellationToken ct) =>
        {
            try
            {
                var apiQuery = QueryStringQueryBinder.BindCursor(httpContext.Request.Query, FieldNamesOf(httpContext));
                var defaults = httpContext.RequestServices.GetRequiredService<PaginationDefaultsResolver>().Resolve(httpContext);
                var query = apiQuery.ToPagedQuery<T, TKey>(defaults);

                var service = httpContext.RequestServices.GetRequiredService<IFerretQueryService>();
                return Results.Ok(await service.SearchCursorAsync(query, ct));
            }
            catch (FerretQueryException ex)
            {
                return FerretProblems.ToResult(httpContext, ex);
            }
        });
    }
}
