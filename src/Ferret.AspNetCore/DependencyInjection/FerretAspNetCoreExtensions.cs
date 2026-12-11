using Ferret.AspNetCore.Binding;
using Ferret.AspNetCore.FieldNames;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ferret.AspNetCore.DependencyInjection;

public static class FerretAspNetCoreExtensions
{
    /// <summary>
    /// Registers <see cref="PaginationDefaultsResolver"/>. Enough for <c>MapFerret</c>
    /// endpoints, which parse the query string directly.
    /// </summary>
    /// <remarks>
    /// MVC controllers taking <c>[FromQuery] OffsetApiQuery</c> should also call
    /// <see cref="AddFerretMvcBinding"/> — see its remarks for why.
    /// </remarks>
    public static IServiceCollection AddFerretAspNetCore(
        this IServiceCollection services, Action<FerretAspNetCoreOptions>? configure = null)
    {
        services.AddSingleton<PaginationDefaultsResolver>();
        services.TryAddScoped<FerretMultiSearch>();
        return AddFieldNames(services, configure);
    }

    /// <summary>
    /// Binds <see cref="OffsetApiQuery"/> / <see cref="CursorApiQuery"/> action parameters
    /// from the query string in one step, using the same parser as <c>MapFerret</c>.
    /// Call alongside <c>AddControllers()</c> when controllers accept these types.
    /// </summary>
    /// <remarks>
    /// Without this, MVC binds them as complex objects prefixed by the action parameter
    /// name: <c>Get([FromQuery] OffsetApiQuery q)</c> makes MVC look for <c>q.Q</c>,
    /// <c>q.limit</c>, … the moment a request carries <c>?q=</c>, so every property
    /// silently takes its default and searches quietly return unfiltered pages.
    /// <para>With <c>AddOpenApi()</c>, also documents those parameters and the paging result via
    /// <see cref="FerretMvcOpenApiOperationTransformer"/>.</para>
    /// </remarks>
    public static IServiceCollection AddFerretMvcBinding(
        this IServiceCollection services, Action<FerretAspNetCoreOptions>? configure = null)
    {
        services.TryAddScoped<FerretMultiSearch>();
        services.Configure<MvcOptions>(o =>
        {
            o.ModelBinderProviders.Insert(0, new FerretQueryModelBinderProvider());
            o.Filters.Add<FerretProblemDetailsFilter>();
        });
        // Applies to every OpenAPI document; inert when AddOpenApi() is never called.
        services.ConfigureAll<OpenApiOptions>(o => o.AddOperationTransformer<FerretMvcOpenApiOperationTransformer>());
        return AddFieldNames(services, configure);
    }

    // Replace only when configured, so a later call without options never resets an earlier choice.
    private static IServiceCollection AddFieldNames(
        IServiceCollection services, Action<FerretAspNetCoreOptions>? configure)
    {
        if (configure is null) return services;
        var options = new FerretAspNetCoreOptions();
        configure(options);
        if (options.FieldNames is { } names)
            services.Replace(ServiceDescriptor.Singleton(names));
        return services;
    }
}
