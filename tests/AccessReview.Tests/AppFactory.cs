using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests;

// Production on purpose: Development shows the developer exception page, which is
// exactly the leak these tests look for.
public sealed class AppFactory : WebApplicationFactory<Program>
{
    public const string ThrowPath = "/test/throw";
    public const string ExceptionMarker = "marker-from-unhandled-exception";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("App:PublicUrl", "https://reviews.example.test");
        // Startup requires one; nothing these tests call opens a connection.
        builder.UseSetting("ConnectionStrings:App", "Host=unused.invalid;Database=unused");
        builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter>(new ThrowingPathFilter()));
    }

    // Appends a path that throws after the app's own pipeline, so the app's exception
    // handling sees a real unhandled exception without a test-only endpoint in the app.
    private sealed class ThrowingPathFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Use((HttpContext context, RequestDelegate nextMiddleware) =>
                context.Request.Path == ThrowPath
                    ? throw new InvalidOperationException(ExceptionMarker)
                    : nextMiddleware(context));
        };
    }
}
