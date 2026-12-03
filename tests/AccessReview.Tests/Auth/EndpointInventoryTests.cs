using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests.Auth;

/// <summary>
/// SR6, threat E3: every endpoint says who may call it. The fallback policy already closes a
/// forgotten one; this test makes forgetting a build failure instead of a silent 401.
/// </summary>
public sealed class EndpointInventoryTests(AppFactory factory) : IClassFixture<AppFactory>
{
    public const string Anonymous = "anonymous";

    [Fact]
    public void EveryEndpointDeclaresExactlyOneNamedPolicyOrAnonymous()
    {
        var endpoints = AppEndpoints(factory.Services);

        var undeclared = endpoints
            .Select(e => (Name: Describe(e), Access: AccessOf(e)))
            .Where(e => e.Access is null)
            .Select(e => e.Name)
            .ToList();

        Assert.True(undeclared.Count == 0,
            "These endpoints need .RequireAuthorization(Policies.X) or .AllowAnonymous():\n" + string.Join("\n", undeclared));
    }

    [Fact]
    public void EveryEndpointHasOneMatchingLineInTheAccessMatrix()
    {
        var actual = AppEndpoints(factory.Services).ToDictionary(Describe, AccessOf);
        var matrix = AccessMatrix.Rows.ToDictionary(r => r.Endpoint, r => (string?)r.Access);

        var missing = actual.Keys.Except(matrix.Keys).Select(e => $"no matrix line: {e} ({actual[e] ?? "undeclared"})");
        var stale = matrix.Keys.Except(actual.Keys).Select(e => $"matrix line for an endpoint that doesn't exist: {e}");
        var differs = actual.Keys.Intersect(matrix.Keys).Where(e => actual[e] != matrix[e])
            .Select(e => $"{e}: the code says {actual[e] ?? "undeclared"}, the matrix says {matrix[e]}");
        var problems = missing.Concat(stale).Concat(differs).ToList();

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void TheInventorySeesTheAppsEndpoints()
    {
        // Guards against the test above passing because it found nothing to check.
        var names = AppEndpoints(factory.Services).Select(Describe).ToList();

        Assert.Contains("POST /api/v1/auth/login", names);
        Assert.Contains("POST /api/v1/invitations/preview", names);
        Assert.Contains(names, n => n.EndsWith(" /health/live", StringComparison.Ordinal));
    }

    [Fact]
    public void TheRuleRejectsTheMistakesItIsThereFor()
    {
        Assert.Equal(Policies.Admin, AccessOf(Fake(new AuthorizeAttribute(Policies.Admin))));
        Assert.Equal(Anonymous, AccessOf(Fake(new AllowAnonymousAttribute())));

        // Nothing declared: only the fallback covers it.
        Assert.Null(AccessOf(Fake()));
        // .RequireAuthorization() with no name means "signed in" by accident, not by decision.
        Assert.Null(AccessOf(Fake(new AuthorizeAttribute())));
        // A typo'd or unregistered policy name.
        Assert.Null(AccessOf(Fake(new AuthorizeAttribute("admn"))));
        // Two policies stack; one decision per endpoint keeps the matrix readable.
        Assert.Null(AccessOf(Fake(new AuthorizeAttribute(Policies.Admin), new AuthorizeAttribute(Policies.SignedIn))));
        // AllowAnonymous silently wins over a policy, which is almost certainly a mistake.
        Assert.Null(AccessOf(Fake(new AuthorizeAttribute(Policies.Admin), new AllowAnonymousAttribute())));
    }

    public static IReadOnlyList<RouteEndpoint> AppEndpoints(IServiceProvider services) =>
        services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();

    public static string Describe(RouteEndpoint endpoint)
    {
        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"];
        // A group's MapPost("") can come out as "/api/v1/invitations/"; the matrix writes it without the slash.
        var path = "/" + endpoint.RoutePattern.RawText?.Trim('/');
        return $"{string.Join(",", methods)} {path}";
    }

    /// <summary>The endpoint's one named policy, <see cref="Anonymous"/>, or null if it isn't declared properly.</summary>
    public static string? AccessOf(Endpoint endpoint)
    {
        var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
        var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToList();
        return (anonymous, policies) switch
        {
            (true, []) => Anonymous,
            (false, [{ } name]) when Policies.All.Contains(name) => name,
            _ => null,
        };
    }

    private static RouteEndpoint Fake(params object[] metadata) =>
        new(_ => Task.CompletedTask, RoutePatternFactory.Parse("/x"), 0, new EndpointMetadataCollection(metadata), "x");
}
