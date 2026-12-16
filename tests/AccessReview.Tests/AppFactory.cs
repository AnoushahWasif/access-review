using System.Security.Claims;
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
    // Under /api so the web app fallback (any other GET) never answers it first.
    public const string ThrowPath = "/api/test/throw";
    public const string ExceptionMarker = "marker-from-unhandled-exception";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("App:PublicUrl", "https://reviews.example.test");
        builder.UseWebRoot(TestWebRoot.Path);
        // Startup requires one; nothing these tests call opens a connection.
        builder.UseSetting("ConnectionStrings:App", "Host=unused.invalid;Database=unused");
        builder.UseSetting("App:SecondFactorKeyPath", Auth.TestSecondFactorKey.KeyPath);
        builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter>(new ThrowingPathFilter()));
    }

    // Appends a path that throws after the app's own pipeline, so the app's exception
    // handling sees a real unhandled exception without a test-only endpoint in the app.
    // The request is given a signed-in user first, or the sign-in fallback would stop it at 401.
    private sealed class ThrowingPathFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate nextMiddleware) =>
            {
                if (context.Request.Path == ThrowPath)
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
                }
                return nextMiddleware(context);
            });
            next(app);
            app.Use((HttpContext context, RequestDelegate nextMiddleware) =>
                context.Request.Path == ThrowPath
                    ? throw new InvalidOperationException(ExceptionMarker)
                    : nextMiddleware(context));
        };
    }
}
