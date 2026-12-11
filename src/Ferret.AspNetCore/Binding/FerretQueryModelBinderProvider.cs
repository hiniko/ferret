using Ferret.AspNetCore.FieldNames;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Ferret.AspNetCore.Binding;

/// <summary>
/// Binds <see cref="OffsetApiQuery"/>, <see cref="CursorApiQuery"/> and <see cref="MultiSearchApiQuery"/> action parameters
/// straight from the query string, bypassing MVC's complex-object binder.
/// </summary>
/// <remarks>
/// MVC prefixes complex-object binding with the action parameter name. An action written
/// as <c>Get([FromQuery] OffsetApiQuery q)</c> therefore makes MVC look for <c>q.Q</c>,
/// <c>q.limit</c>, … as soon as the request carries a <c>?q=</c> key — and every property
/// silently falls back to its default. Binding the whole type in one step removes the
/// dependency on what the parameter happens to be called.
/// </remarks>
public sealed class FerretQueryModelBinderProvider : IModelBinderProvider
{
    public IModelBinder? GetBinder(ModelBinderProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Metadata.ModelType == typeof(OffsetApiQuery))
            return new FerretQueryModelBinder(static (q, n) => QueryStringQueryBinder.BindOffset(q, n));

        if (context.Metadata.ModelType == typeof(CursorApiQuery))
            return new FerretQueryModelBinder(static (q, n) => QueryStringQueryBinder.BindCursor(q, n));

        if (context.Metadata.ModelType == typeof(MultiSearchApiQuery))
            return new FerretQueryModelBinder(static (q, _) => QueryStringQueryBinder.BindMultiSearch(q));

        return null;
    }
}

internal sealed class FerretQueryModelBinder : IModelBinder
{
    private readonly Func<IQueryCollection, IFerretFieldNameResolver, object> _bind;

    public FerretQueryModelBinder(Func<IQueryCollection, IFerretFieldNameResolver, object> bind) => _bind = bind;

    public Task BindModelAsync(ModelBindingContext bindingContext)
    {
        ArgumentNullException.ThrowIfNull(bindingContext);

        bindingContext.Result = ModelBindingResult.Success(
            _bind(bindingContext.HttpContext.Request.Query,
                bindingContext.HttpContext.RequestServices.GetService<IFerretFieldNameResolver>() ?? FerretFieldNames.Identity));
        return Task.CompletedTask;
    }
}
