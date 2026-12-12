using Ferret.Abstractions.Querying;
using Ferret.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.AspNetCore.Tests.Endpoints;

public class MapFerretTestApp
{
    public static WebApplication Build(IFerretQueryService service, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddFerretAspNetCore();
        builder.Services.AddSingleton(service);
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseExceptionHandler(e => e.Run(c => { c.Response.StatusCode = 500; return Task.CompletedTask; }));
        app.MapFerret<MapFerretOffsetTests.Product, int>("/api/products");
        return app;
    }
}
