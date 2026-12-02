using Microsoft.AspNetCore.Antiforgery;

namespace AccessReview.Web.Auth;

/// <summary>
/// SR3. ASP.NET Core only checks anti-forgery tokens automatically on form posts, and this API
/// takes JSON, so every state-changing /api request is checked here, sign-in included.
/// </summary>
internal static class CsrfProtection
{
    public const string HeaderName = "X-XSRF-TOKEN";

    public static IApplicationBuilder UseCsrfProtection(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (IsStateChanging(context.Request) && context.Request.Path.StartsWithSegments("/api"))
            {
                var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
                if (!await antiforgery.IsRequestValidAsync(context))
                {
                    await Results.Problem(
                        statusCode: StatusCodes.Status400BadRequest,
                        title: "Missing or invalid anti-forgery token",
                        detail: $"Get a token from GET /api/v1/auth/csrf (or /api/v1/auth/me once signed in) and send it in the {HeaderName} header.")
                        .ExecuteAsync(context);
                    return;
                }
            }
            await next(context);
        });

    private static bool IsStateChanging(HttpRequest request) =>
        !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
          || HttpMethods.IsOptions(request.Method) || HttpMethods.IsTrace(request.Method));
}
