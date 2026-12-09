using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;

namespace AccessReview.Web;

/// <summary>
/// Serves the built React app from this origin (decision 13). Its files are code, never data, so
/// they're anonymous; everything the app shows comes from /api, behind sign-in.
/// </summary>
internal static class SpaHosting
{
    public const string ConstraintName = "spa";
    public const string FallbackPattern = "{*path:" + ConstraintName + "}";

    public static IServiceCollection AddSpaHosting(this IServiceCollection services) =>
        services.Configure<RouteOptions>(options => options.SetParameterPolicy<SpaPathConstraint>(ConstraintName));

    public static IApplicationBuilder UseSpaFiles(this IApplicationBuilder app) =>
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = SetCaching });

    public static IEndpointConventionBuilder MapSpaFallback(this IEndpointRouteBuilder app) =>
        app.MapGet(FallbackPattern, (RequestDelegate)ServeIndexAsync).AllowAnonymous();

    private static async Task ServeIndexAsync(HttpContext context)
    {
        var index = context.RequestServices.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider.GetFileInfo("index.html");
        if (!index.Exists)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.SendFileAsync(index, context.RequestAborted);
    }

    private static void SetCaching(StaticFileResponseContext context)
    {
        // Vite puts a content hash in every file name under /assets, so a new build is a new URL.
        context.Context.Response.Headers.CacheControl =
            context.Context.Request.Path.StartsWithSegments("/assets", StringComparison.Ordinal)
                ? "public, max-age=31536000, immutable"
                : "no-cache";
    }
}

/// <summary>
/// Which paths are the app's own pages. Not /api or /health, which must keep their own answers
/// (an unknown API route stays 401), and not anything that looks like a file: a missing script
/// should be a 404, not index.html served as JavaScript.
/// </summary>
internal sealed class SpaPathConstraint : IRouteConstraint
{
    public bool Match(HttpContext? httpContext, IRouter? route, string routeKey, RouteValueDictionary values, RouteDirection routeDirection)
    {
        ArgumentNullException.ThrowIfNull(values);
        return IsAppPage(values.TryGetValue(routeKey, out var value) ? value as string : null);
    }

    public static bool IsAppPage(string? path)
    {
        path ??= "";
        var first = path.Split('/')[0];
        if (first.Equals("api", StringComparison.OrdinalIgnoreCase) || first.Equals("health", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var last = path.TrimEnd('/').Split('/')[^1];
        return !last.Contains('.', StringComparison.Ordinal);
    }
}
