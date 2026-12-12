using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Ferret.AspNetCore.FieldNames;

namespace Ferret.AspNetCore;

/// <summary>
/// Turns a <see cref="FerretQueryException"/> thrown by an MVC action (or its model binding) into a
/// 400 ProblemDetails with <c>field</c>, <c>parameter</c> and <c>kind</c> extensions, unless an
/// <see cref="IFerretFaultHandler"/> replaces the exception. Registered by <c>AddFerretMvcBinding</c>.
/// </summary>
public sealed class FerretProblemDetailsFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not FerretQueryException ex) return;

        var services = context.HttpContext.RequestServices;
        var names = services.GetService(typeof(IFerretFieldNameResolver)) as IFerretFieldNameResolver;
        FerretFault fault;
        try
        {
            fault = FerretProblems.Handle(services, ex, FerretProblems.WireFault(ex, names));
        }
        catch (Exception replacement)
        {
            // Unhandled: MVC rethrows the context's exception, now the handler's.
            context.Exception = replacement;
            return;
        }

        var factory = (ProblemDetailsFactory)services.GetService(typeof(ProblemDetailsFactory))!;
        var problem = factory.CreateProblemDetails(
            context.HttpContext, StatusCodes.Status400BadRequest, FerretProblems.Title,
            detail: FerretProblems.Detail(fault));
        foreach (var (key, value) in FerretProblems.Extensions(fault)) problem.Extensions[key] = value;

        context.Result = new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status400BadRequest,
            ContentTypes = { "application/problem+json" },
        };
        context.ExceptionHandled = true;
    }
}
