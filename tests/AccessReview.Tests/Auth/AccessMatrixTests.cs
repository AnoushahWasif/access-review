using System.Net;
using System.Net.Http.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Database;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests.Auth;

public sealed class AccessMatrixTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Caller(string Name, HttpClient Browser, string Csrf, Func<AccessMatrix.Row, int> Expected);

    /// <summary>Runs every cell and reports every wrong one, so one failure doesn't hide the rest.</summary>
    [Fact]
    public async Task EveryEndpointGivesEveryCallerTheExpectedStatus()
    {
        await using var app = await StartAsync();
        using var anonymous = Browser(app, 1);
        using var member = Browser(app, 2);
        using var auditor = Browser(app, 3);
        using var admin = Browser(app, 4);
        using var disabled = Browser(app, 5);
        var callers = new[]
        {
            new Caller("anonymous", anonymous, await anonymous.CsrfAsync(), r => r.Anonymous),
            await SignedInAsync(app, member, "member", Roles.Member, r => r.Member),
            await SignedInAsync(app, auditor, "auditor", Roles.Auditor, r => r.Auditor),
            await SignedInAsync(app, admin, "admin", Roles.Admin, r => r.Admin),
            await DisabledAsync(app, disabled),
        };

        var wrong = new List<string>();
        foreach (var row in AccessMatrix.Rows)
        {
            foreach (var caller in callers)
            {
                using var request = new HttpRequestMessage(row.Method, new Uri(row.Path, UriKind.Relative));
                if (row.Method != HttpMethod.Get)
                {
                    request.Content = JsonContent.Create(new { });
                    request.Headers.Add("X-XSRF-TOKEN", caller.Csrf);
                }
                using var response = await caller.Browser.SendAsync(request, Ct);
                var expected = caller.Expected(row);
                if ((int)response.StatusCode != expected)
                {
                    wrong.Add($"{row.Endpoint} as {caller.Name}: expected {expected}, got {(int)response.StatusCode}");
                }
                // The CSRF check also answers 400; a cell expecting the endpoint's own 400 must not pass on that.
                else if (response.StatusCode == HttpStatusCode.BadRequest
                    && (await response.Content.ReadAsStringAsync(Ct)).Contains("anti-forgery", StringComparison.Ordinal))
                {
                    wrong.Add($"{row.Endpoint} as {caller.Name}: 400 came from the CSRF check, not the endpoint");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    private async Task<AuthTestApp> StartAsync() =>
        new(await (await postgres.CreateDatabaseAsync()).MigrateAsync(), services =>
        {
            // Every request checks the stamp, so disabling takes effect at once (the real interval is 1 minute).
            services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);
            services.AddSingleton<IStartupFilter>(new ClientAddressFilter());
        });

    // Each caller is a different person on a different machine, so each gets its own sign-in
    // rate limit partition, as it would in production.
    private static HttpClient Browser(AuthTestApp app, int machine)
    {
        var browser = app.Browser();
        browser.DefaultRequestHeaders.Add(ClientAddressFilter.Header, $"10.0.0.{machine}");
        return browser;
    }

    private static async Task<Caller> SignedInAsync(
        AuthTestApp app, HttpClient browser, string name, string role, Func<AccessMatrix.Row, int> expected)
    {
        var email = $"{name}@example.test";
        var (_, key) = await app.CreateUserAsync(email, role, totp: role == Roles.Admin);
        using (var login = await browser.LoginAsync(email, AuthTestApp.Password))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }
        if (key is not null)
        {
            using var totp = await browser.PostJsonAsync(
                "/api/v1/auth/totp", new { code = Totp.Code(key, DateTimeOffset.UtcNow) }, await browser.CsrfAsync());
            Assert.Equal(HttpStatusCode.OK, totp.StatusCode);
        }
        return new Caller(name, browser, await browser.SignedInCsrfAsync(), expected);
    }

    /// <summary>
    /// Signed in, then disabled. Its expected answers are the anonymous column, which only
    /// proves something because the session is shown to work first.
    /// </summary>
    private static async Task<Caller> DisabledAsync(AuthTestApp app, HttpClient browser)
    {
        const string email = "disabled@example.test";
        var (user, _) = await app.CreateUserAsync(email);
        using (await browser.LoginAsync(email, AuthTestApp.Password))
        {
        }
        using (var before = await browser.MeAsync())
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        await app.WithUserAsync(user.Id, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });
        // The token from before was bound to the user; a real browser would fetch a new one.
        return new Caller("disabled", browser, await browser.CsrfAsync(), r => r.Anonymous);
    }

    private sealed class ClientAddressFilter : IStartupFilter
    {
        public const string Header = "X-Test-Client-Address";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate nextMiddleware) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[Header].ToString(), out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
