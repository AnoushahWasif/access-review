using System.Net;
using AccessReview.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests;

// #12: forwarded headers count only when they come from a listed proxy.
public sealed class ProxyHeadersTests(AppFactory factory) : IClassFixture<AppFactory>
{
    private const string EchoPath = "/api/test/client";
    private const string Proxy = "10.0.0.5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Seen(bool Hsts, string Client);

    // HSTS is never sent to localhost, so requests use the public host name.
    private async Task<Seen> SendAsync(string? trusted, string remote, string? forwardedFor = null, string? forwardedProto = null)
    {
        await using var app = factory.WithWebHostBuilder(builder =>
        {
            if (trusted is not null)
            {
                builder.UseSetting($"{ProxyHeaders.Setting}:0", trusted);
            }
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new EchoFilter()));
        });
        var context = await app.Server.SendAsync(http =>
        {
            http.Connection.RemoteIpAddress = IPAddress.Parse(remote);
            http.Request.Method = HttpMethods.Get;
            http.Request.Host = new HostString("reviews.example.test");
            http.Request.Path = EchoPath;
            if (forwardedFor is not null)
            {
                http.Request.Headers["X-Forwarded-For"] = forwardedFor;
            }
            if (forwardedProto is not null)
            {
                http.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
            }
        }, Ct);
        using var reader = new StreamReader(context.Response.Body);
        return new Seen(context.Response.Headers.ContainsKey("Strict-Transport-Security"), await reader.ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task HttpsForwardedByTrustedProxyGetsHsts()
    {
        var seen = await SendAsync(Proxy, Proxy, "203.0.113.7", "https");

        Assert.True(seen.Hsts);
        Assert.Equal("203.0.113.7 https", seen.Client);
    }

    [Fact]
    public async Task PlainHttpWithoutForwardedHeadersGetsNoHsts()
    {
        var seen = await SendAsync(Proxy, Proxy);

        Assert.False(seen.Hsts);
        Assert.Equal($"{Proxy} http", seen.Client);
    }

    [Fact]
    public async Task ForwardedHeadersFromAnUnlistedAddressAreIgnored()
    {
        var seen = await SendAsync(Proxy, "198.51.100.9", "203.0.113.7", "https");

        Assert.False(seen.Hsts);
        Assert.Equal("198.51.100.9 http", seen.Client);
    }

    // ASP.NET trusts loopback by default; here nothing is trusted unless it's listed.
    [Fact]
    public async Task WithNoProxiesListedEvenLoopbackIsIgnored()
    {
        var seen = await SendAsync(null, "127.0.0.1", "203.0.113.7", "https");

        Assert.False(seen.Hsts);
        Assert.Equal("127.0.0.1 http", seen.Client);
    }

    [Fact]
    public async Task ListedLoopbackIsTrusted()
    {
        var seen = await SendAsync("127.0.0.1", "127.0.0.1", "203.0.113.7", "https");

        Assert.True(seen.Hsts);
        Assert.Equal("203.0.113.7 https", seen.Client);
    }

    // The client wrote 192.0.2.1 itself, and the proxy appended the address it really saw.
    [Fact]
    public async Task AnAddressTheClientWroteIsNotBelieved()
    {
        var seen = await SendAsync(Proxy, Proxy, "192.0.2.1, 203.0.113.7", "https, https");

        Assert.Equal("203.0.113.7 https", seen.Client);
    }

    [Fact]
    public async Task ChainOfListedProxiesIsFollowedBackToTheClient()
    {
        var seen = await SendAsync("10.0.0.0/24", "10.0.0.5", "203.0.113.7, 10.0.0.9", "https, https");

        Assert.True(seen.Hsts);
        Assert.Equal("203.0.113.7 https", seen.Client);
    }

    // Kestrel on a dual-stack socket reports IPv4 clients this way.
    [Fact]
    public async Task IPv4MappedProxyAddressIsTrusted()
    {
        var seen = await SendAsync(Proxy, $"::ffff:{Proxy}", "203.0.113.7", "https");

        Assert.Equal("203.0.113.7 https", seen.Client);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("10.0.0.0/8")]
    [InlineData("2001:db8::1")]
    [InlineData("2001:db8::/32")]
    [InlineData(" 10.0.0.5 ")]
    public void ValidEntriesAreAccepted(string entry) => Assert.True(ProxyHeaders.IsValid([entry]));

    [Theory]
    [InlineData("")]
    [InlineData("proxy.internal")]
    [InlineData("10")]
    [InlineData("10.1")]
    [InlineData("10.0.0.5/24")]
    [InlineData("10.0.0.0/33")]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    public void BadEntriesAreRefused(string entry) => Assert.False(ProxyHeaders.IsValid(["10.0.0.5", entry]));

    [Fact]
    public void NoEntriesIsValid() => Assert.True(ProxyHeaders.IsValid([]));

    [Fact]
    public void BadSettingStopsStartup()
    {
        using var app = factory.WithWebHostBuilder(builder => builder.UseSetting($"{ProxyHeaders.Setting}:0", "0.0.0.0/0"));

        var error = Assert.ThrowsAny<Exception>(() => app.Server);
        Assert.Contains("App:TrustedProxies", error.ToString(), StringComparison.Ordinal);
    }

    // Answers after the app's own pipeline with the client address and scheme the app ended up with.
    private sealed class EchoFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate nextMiddleware) =>
            {
                if (context.Request.Path == EchoPath)
                {
                    // The sign-in fallback would stop an anonymous request at 401 first.
                    context.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test"));
                }
                return nextMiddleware(context);
            });
            next(app);
            app.Use((HttpContext context, RequestDelegate nextMiddleware) =>
                context.Request.Path == EchoPath
                    ? context.Response.WriteAsync($"{context.Connection.RemoteIpAddress} {context.Request.Scheme}", context.RequestAborted)
                    : nextMiddleware(context));
        };
    }
}
