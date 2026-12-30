using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace AccessReview.Web.Auth;

internal static partial class SsoSetup
{
    public const string Scheme = "company";
    public const string CallbackPath = "/signin-oidc";

    public static IServiceCollection AddCompanySignIn(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Sso").Get<SsoSettings>();
        if (settings is not { IsSet: true })
        {
            return services.AddSingleton(new CompanySignIn(Name: null));
        }
        if (settings.Problems() is { Count: > 0 } problems)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        services.AddSingleton(new CompanySignIn(settings.Name!.Trim()));
        services.AddScoped<SsoCallback>();
        services.AddAuthentication().AddOpenIdConnect(Scheme, options => Configure(options, settings));
        return services;
    }

    private static void Configure(OpenIdConnectOptions options, SsoSettings settings)
    {
        options.Authority = settings.Authority!.ToString();
        options.ClientId = settings.ClientId;
        options.ClientSecret = settings.ReadSecret();
        options.ResponseType = OpenIdConnectResponseType.Code;
        // The answer comes back as a plain link, so the cookies below can be Lax. A form post would need SameSite=None.
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.UsePkce = true;
        options.CallbackPath = CallbackPath;
        // Not used, and each would answer anyone: one of them signs people out.
        options.RemoteSignOutPath = default;
        options.SignedOutCallbackPath = default;
        // Only who they are at the provider. Names and emails aren't asked for, so they can't be trusted by mistake.
        options.Scope.Clear();
        options.Scope.Add(OpenIdConnectScope.OpenId);
        options.MapInboundClaims = false;
        // Dropped by default. The provider's id for a person is only unique together with the provider.
        options.ClaimActions.Remove(SsoCallback.IssuerClaim);
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = false;
        options.DisableTelemetry = true;
        options.RemoteAuthenticationTimeout = TimeSpan.FromMinutes(10);
        // Required, but never written to: SsoCallback answers before the handler would.
        options.SignInScheme = IdentityConstants.ExternalScheme;
        Harden(options.CorrelationCookie, "__Secure-ar-sso.");
        Harden(options.NonceCookie, "__Secure-ar-sso-nonce.");

        options.Events.OnRedirectToIdentityProvider = context =>
        {
            // From App:PublicUrl, like every other link, and not from the request's Host header (#13).
            context.ProtocolMessage.RedirectUri = context.HttpContext.RequestServices
                .GetRequiredService<IOptions<AppSettings>>().Value.Link(CallbackPath.TrimStart('/')).AbsoluteUri;
            return Task.CompletedTask;
        };
        options.Events.OnTicketReceived = async context =>
        {
            var callback = context.HttpContext.RequestServices.GetRequiredService<SsoCallback>();
            var next = await callback.CompleteAsync(context.Principal, context.Properties, context.HttpContext.RequestAborted);
            // Not ToString(), which undoes some of the escaping: a header can't hold an "ë".
            context.Response.Redirect(next.AbsoluteUri);
            context.HandleResponse();
        };
        options.Events.OnAccessDenied = context =>
        {
            Return(context.HttpContext, context.Properties, SsoCallback.Cancelled);
            context.HandleResponse();
            return Task.CompletedTask;
        };
        options.Events.OnRemoteFailure = context =>
        {
            LogFailed(context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger(typeof(SsoSetup).FullName!), context.Failure);
            Return(context.HttpContext, context.Properties, SsoCallback.Failed);
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }

    private static void Return(HttpContext context, AuthenticationProperties? properties, string outcome) =>
        context.Response.Redirect(
            context.RequestServices.GetRequiredService<SsoCallback>().Page(properties, outcome).AbsoluteUri);

    private static void Harden(CookieBuilder cookie, string name)
    {
        cookie.Name = name;
        cookie.HttpOnly = true;
        cookie.SecurePolicy = CookieSecurePolicy.Always;
        // Not Strict like the others: the browser comes back from another site, and has to bring these along.
        cookie.SameSite = SameSiteMode.Lax;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Signing in through the identity provider failed")]
    private static partial void LogFailed(ILogger logger, Exception? exception);
}
