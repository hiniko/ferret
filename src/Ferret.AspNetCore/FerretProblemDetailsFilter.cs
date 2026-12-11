using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Ferret.AspNetCore.FieldNames;

namespace Ferret.AspNetCore;

/// <summary>
/// Turns a <see cref="FerretQueryException"/> thrown by an MVC action (or its model binding) into a
/// 400 ProblemDetails with a <c>field</c> extension. Registered by <c>AddFerretMvcBinding</c>.
/// </summary>
public sealed class FerretProblemDetailsFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not FerretQueryException ex) return;

        var services = context.HttpContext.RequestServices;
        var names = services.GetService(typeof(IFerretFieldNameResolver)) as IFerretFieldNameResolver;
        var factory = (ProblemDetailsFactory)services.GetService(typeof(ProblemDetailsFactory))!;
        var problem = factory.CreateProblemDetails(
            context.HttpContext, StatusCodes.Status400BadRequest, FerretProblems.Title,
            detail: FerretProblems.Detail(ex, names));
        problem.Extensions["field"] = FerretProblems.WireField(ex, names);

        context.Result = new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status400BadRequest,
            ContentTypes = { "application/problem+json" },
        };
        context.ExceptionHandled = true;
    }
}
