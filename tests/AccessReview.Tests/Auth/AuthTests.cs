using System.Net;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AccessReview.Tests.Auth;

public sealed class AuthTests(PostgresFixture postgres)
{
    private const string Email = "lead@example.test";
    private const string Password = AuthTestApp.Password;

    private async Task<AuthTestApp> StartAsync(Action<IServiceCollection>? configureServices = null) =>
        new(await (await postgres.CreateDatabaseAsync()).MigrateAsync(), configureServices);

    [Fact]
    public async Task SignInSetsAHardenedSessionCookie()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();

        using var login = await browser.LoginAsync(Email, Password);

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal("signed_in", (await login.JsonAsync()).GetProperty("status").GetString());
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-ar-session=", StringComparison.Ordinal));
        foreach (var flag in new[] { "path=/", "secure", "samesite=strict", "httponly" })
        {
            Assert.Contains(flag, cookie, StringComparison.OrdinalIgnoreCase);
        }
        // A session cookie: gone when the browser closes.
        Assert.DoesNotContain("expires=", cookie, StringComparison.OrdinalIgnoreCase);

        using var me = await browser.MeAsync();
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal(Email, (await me.JsonAsync()).GetProperty("email").GetString());
    }

    [Fact]
    public async Task MeWithoutASessionIs401()
    {
        await using var app = await StartAsync();
        using var browser = app.Browser();

        using var me = await browser.MeAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Fact]
    public async Task UnknownEmailWrongPasswordLockedAndDisabledAllLookTheSame()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync(Email);
        var (locked, _) = await app.CreateUserAsync("locked@example.test");
        var (disabled, _) = await app.CreateUserAsync("gone@example.test");
        await app.WithUserAsync(locked.Id, (users, u) => users.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddHours(1)));
        await app.WithUserAsync(disabled.Id, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });
        using var browser = app.Browser();

        var answers = new List<string>();
        foreach (var (email, password) in new[]
                 {
                     ("nobody@example.test", Password),
                     (Email, Password + "!"),
                     ("locked@example.test", Password),
                     ("gone@example.test", Password),
                 })
        {
            using var response = await browser.LoginAsync(email, password);
            var body = await response.JsonAsync();
            answers.Add($"{(int)response.StatusCode} {body.GetProperty("title")} {body.GetProperty("detail")}");
        }

        Assert.Single(answers.Distinct());
        Assert.StartsWith("401 ", answers[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task FiveWrongPasswordsLockOutEvenTheRightOne()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();

        for (var i = 0; i < 5; i++)
        {
            using var wrong = await browser.LoginAsync(Email, $"wrong password number {i}");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }
        using var right = await browser.LoginAsync(Email, Password);

        Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
    }

    [Fact]
    public async Task StateChangingRequestsNeedTheAntiForgeryToken()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();

        using var noToken = await browser.PostJsonAsync("/api/v1/auth/login", new { email = Email, password = Password }, csrf: null);
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Contains("anti-forgery", (await noToken.JsonAsync()).GetProperty("title").GetString(), StringComparison.Ordinal);

        // The token from before sign-in is bound to "anonymous" and stops working after it.
        var anonymousToken = await browser.CsrfAsync();
        using (await browser.PostJsonAsync("/api/v1/auth/login", new { email = Email, password = Password }, anonymousToken))
        {
        }
        using var staleToken = await browser.PostJsonAsync("/api/v1/auth/logout", new { }, anonymousToken);
        Assert.Equal(HttpStatusCode.BadRequest, staleToken.StatusCode);
    }

    [Fact]
    public async Task LogoutEndsTheSession()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();
        using (await browser.LoginAsync(Email, Password))
        {
        }

        using var logout = await browser.PostJsonAsync("/api/v1/auth/logout", new { }, await browser.SignedInCsrfAsync());
        using var me = await browser.MeAsync();

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Fact]
    public async Task TotpUsersNeedTheSecondStep()
    {
        await using var app = await StartAsync();
        var (_, key) = await app.CreateUserAsync(Email, totp: true);
        using var browser = app.Browser();

        using var login = await browser.LoginAsync(Email, Password);
        Assert.Equal("totp_required", (await login.JsonAsync()).GetProperty("status").GetString());
        using (var notYet = await browser.MeAsync())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, notYet.StatusCode);
        }

        var code = Totp.Code(key!, DateTimeOffset.UtcNow);
        var wrong = code == "000000" ? "111111" : "000000";
        using var bad = await browser.PostJsonAsync("/api/v1/auth/totp", new { code = wrong }, await browser.CsrfAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);

        using var good = await browser.PostJsonAsync("/api/v1/auth/totp", new { code }, await browser.CsrfAsync());
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        using var me = await browser.MeAsync();
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    [Fact]
    public async Task ARecoveryCodeWorksOnce()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email, totp: true);
        var codes = new List<string>();
        await app.WithUserAsync(user.Id, async (users, u) =>
            codes.AddRange((await users.GenerateNewTwoFactorRecoveryCodesAsync(u, 10))!));

        using (var first = app.Browser())
        {
            using (await first.LoginAsync(Email, Password))
            {
            }
            using var used = await first.PostJsonAsync("/api/v1/auth/totp", new { recoveryCode = codes[0] }, await first.CsrfAsync());
            Assert.Equal(HttpStatusCode.OK, used.StatusCode);
        }

        using var second = app.Browser();
        using (await second.LoginAsync(Email, Password))
        {
        }
        using var reused = await second.PostJsonAsync("/api/v1/auth/totp", new { recoveryCode = codes[0] }, await second.CsrfAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, reused.StatusCode);
    }

    [Fact]
    public async Task AnAdminWithoutTotpCannotSignIn()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync(Email, Roles.Admin);
        using var browser = app.Browser();

        using var login = await browser.LoginAsync(Email, Password);

        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    [Fact]
    public async Task DisablingAUserEndsTheirSessionAtTheNextStampCheck()
    {
        // The real interval is a minute (SR7); zero makes the check run on every request.
        await using var app = await StartAsync(services =>
            services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero));
        var (user, _) = await app.CreateUserAsync(Email);
        using var browser = app.Browser();
        using (await browser.LoginAsync(Email, Password))
        {
        }
        using (var before = await browser.MeAsync())
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        await app.WithUserAsync(user.Id, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });
        using var after = await browser.MeAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task AnIdleSessionEndsAfterThirtyMinutes()
    {
        var clock = new TestClock();
        await using var app = await StartAsync(services => services.AddSingleton<TimeProvider>(clock));
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();
        using (await browser.LoginAsync(Email, Password))
        {
        }

        clock.Advance(TimeSpan.FromMinutes(31));
        using var me = await browser.MeAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Fact]
    public async Task AnActiveSessionStillEndsAfterEightHours()
    {
        var clock = new TestClock();
        await using var app = await StartAsync(services => services.AddSingleton<TimeProvider>(clock));
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();
        using (await browser.LoginAsync(Email, Password))
        {
        }

        // A request every 20 minutes keeps sliding the idle timeout, up to 7 h 40 min.
        for (var i = 0; i < 23; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(20));
            using var me = await browser.MeAsync();
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }
        clock.Advance(TimeSpan.FromMinutes(25));
        using var past = await browser.MeAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, past.StatusCode);
    }

    [Fact]
    public async Task SignInIsRateLimitedPerClient()
    {
        await using var app = await StartAsync();
        using var browser = app.Browser();
        var csrf = await browser.CsrfAsync();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
        {
            using var response = await browser.PostJsonAsync(
                "/api/v1/auth/login", new { email = $"user{i}@example.test", password = Password }, csrf);
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(10), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[10]);
    }

    [Fact]
    public async Task StartupRefusesAMissingConnectionString()
    {
        var db = new TestDatabase(MigratorConnectionString: "", AppConnectionString: "");
        using var logs = new LogCapture();
        await using var app = new AuthTestApp(db, services => services.AddSingleton<ILoggerProvider>(logs));

        Assert.ThrowsAny<Exception>(() => app.Browser());

        // From the log, not the exception: see StartupRefusesABadPublicUrl (#43).
        Assert.Contains("ConnectionStrings:App is not set", logs.Errors, StringComparison.Ordinal);
    }
}
