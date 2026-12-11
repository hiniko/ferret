using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Ferret.AspNetCore.Binding;

/// <summary>
/// Binds repeated and comma-separated query values into <see cref="IReadOnlyList{String}"/>. MVC's built-in
/// collection binder cannot materialise a read-only interface into an init-only property,
/// so it silently leaves the default empty list in place.
/// Matches <c>QueryStringQueryBinder</c>: each value is split on commas (trimmed, empty entries dropped) and repeated keys accumulate.
/// </summary>
public sealed class StringListBinder : IModelBinder
{
    public Task BindModelAsync(ModelBindingContext bindingContext)
    {
        ArgumentNullException.ThrowIfNull(bindingContext);

        var values = bindingContext.ValueProvider.GetValue(bindingContext.ModelName);
        if (values == ValueProviderResult.None)
        {
            bindingContext.Result = ModelBindingResult.Success(Array.Empty<string>());
            return Task.CompletedTask;
        }

        var parsed = QueryStringQueryBinder.SplitList(values);

        bindingContext.Result = ModelBindingResult.Success(parsed);
        return Task.CompletedTask;
    }
}
