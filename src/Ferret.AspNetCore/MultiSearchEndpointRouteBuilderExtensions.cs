using Ferret.AspNetCore.Binding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Ferret.AspNetCore;

public static class MultiSearchEndpointRouteBuilderExtensions
{
    public static RouteHandlerBuilder MapFerretMultiSearch(
        this IEndpointRouteBuilder endpoints,
        string pattern,
        Action<MultiSearchEndpointOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new MultiSearchEndpointOptions();
        configure(options);
        if (options.Definitions.Count == 0)
        {
            throw new InvalidOperationException("MapFerretMultiSearch requires at least one Entity<T, THit>() registration.");
        }

        var builder = endpoints.MapGet(pattern, async (HttpContext httpContext, CancellationToken ct) =>
        {
            try
            {
                var ms = ActivatorUtilities.GetServiceOrCreateInstance<FerretMultiSearch>(httpContext.RequestServices);
                return Results.Json(await ms.SearchAsync(
                    QueryStringQueryBinder.BindMultiSearch(httpContext.Request.Query), options, null, ct));
            }
            catch (FerretQueryException ex)
            {
                return FerretProblems.ToResult(httpContext, ex);
            }
        });

        builder
            .WithName(options.Name ?? "Ferret_MultiSearch")
            .WithTags(options.Tag ?? "Ferret")
            .WithSummary(options.Summary ?? "Search multiple entity types in one call; grouped top-k hits per type.")
            .ProducesProblem(StatusCodes.Status400BadRequest);
        if (options.Shaper is null)
        {
            builder.Produces<MultiSearchApiResponse>(StatusCodes.Status200OK);
        }
        else
        {
            builder.Produces(StatusCodes.Status200OK);
        }

        if (endpoints.ServiceProvider.GetService<IConfigureOptions<OpenApiOptions>>() is not null)
        {
            builder.AddOpenApiOperationTransformer((operation, context, ct) =>
            {
                DescribeParameters(operation);
                return Task.CompletedTask;
            });
        }

        return builder;
    }

    // Shared with the MVC transformer.
    internal static void DescribeParameters(OpenApiOperation operation)
    {
        operation.Parameters ??= new List<IOpenApiParameter>();
        AddQueryParameter(operation, "q", "Search term.");
        AddQueryParameter(operation, "types", "Comma-separated entity type names to search; defaults to all configured.");
        AddQueryParameter(operation, "limit", "Maximum hits per entity type.");
    }

    private static void AddQueryParameter(OpenApiOperation operation, string name, string description)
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
        });
    }
}
