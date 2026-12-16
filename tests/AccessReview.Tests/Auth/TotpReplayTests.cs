using System.Net;
using System.Text;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Database;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests.Auth;

/// <summary>#31: each authenticator code signs in once, however many sign-ins happen inside its window.</summary>
public sealed class TotpReplayTests(PostgresFixture postgres)
{
    private const string Email = "lead@example.test";
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(30);

    private async Task<(AuthTestApp App, TestClock Clock, AppUser User, string Key)> StartAsync()
    {
        var clock = new TestClock();
        var app = new AuthTestApp(
            await (await postgres.CreateDatabaseAsync()).MigrateAsync(), services => services.AddSingleton<TimeProvider>(clock));
        var (user, key) = await app.CreateUserAsync(Email, totp: true);
        return (app, clock, user, key!);
    }

    /// <summary>A fresh browser: password, then the code. Returns the TOTP step's answer.</summary>
    private static async Task<HttpStatusCode> SignInWithAsync(AuthTestApp app, string code)
    {
        using var browser = app.Browser();
        using (var login = await browser.LoginAsync(Email, AuthTestApp.Password))
        {
            Assert.Equal("totp_required", (await login.JsonAsync()).GetProperty("status").GetString());
        }
        using var totp = await browser.PostJsonAsync("/api/v1/auth/totp", new { code }, await browser.CsrfAsync());
        return totp.StatusCode;
    }

    [Fact]
    public async Task ACodeSignsInOnceThenNotAgainInsideItsWindow()
    {
        var (app, clock, _, key) = await StartAsync();
        await using var running = app;
        var code = Totp.Code(key, clock.GetUtcNow());

        Assert.Equal(HttpStatusCode.OK, await SignInWithAsync(app, code));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInWithAsync(app, code));
    }

    [Fact]
    public async Task TheNextCodeWorksAfterOneIsUsed()
    {
        var (app, clock, _, key) = await StartAsync();
        await using var running = app;

        Assert.Equal(HttpStatusCode.OK, await SignInWithAsync(app, Totp.Code(key, clock.GetUtcNow())));
        clock.Advance(Step);
        Assert.Equal(HttpStatusCode.OK, await SignInWithAsync(app, Totp.Code(key, clock.GetUtcNow())));
    }

    [Fact]
    public async Task AnOlderCodeStillInsideTheDriftIsRefusedOnceANewerOneWasUsed()
    {
        var (app, clock, _, key) = await StartAsync();
        await using var running = app;
        var older = Totp.Code(key, clock.GetUtcNow());
        var newer = Totp.Code(key, clock.GetUtcNow() + Step);

        Assert.Equal(HttpStatusCode.OK, await SignInWithAsync(app, newer));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInWithAsync(app, older));
    }

    [Fact]
    public async Task CodesUpToTwoStepsOldStillWorkButNotThree()
    {
        // Identity's tolerance for a phone clock that's a little off is kept.
        var (app, clock, _, key) = await StartAsync();
        await using var running = app;
        var now = clock.GetUtcNow();

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInWithAsync(app, Totp.Code(key, now - (3 * Step))));
        Assert.Equal(HttpStatusCode.OK, await SignInWithAsync(app, Totp.Code(key, now - (2 * Step))));
    }

    [Fact]
    public async Task TheEnrolmentCodeCantBeUsedAgainToSignIn()
    {
        var (app, clock, user, key) = await StartAsync();
        await using var running = app;
        var code = Totp.Code(key, clock.GetUtcNow());
        await app.WithUserAsync(user.Id, async (users, u) =>
            Assert.True(await users.VerifyTwoFactorTokenAsync(u, TokenOptions.DefaultAuthenticatorProvider, code)));

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInWithAsync(app, code));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("-12345")]
    [InlineData("١٢٣٤٥٦")] // Arabic-Indic digits
    public async Task ACodeThatIsntSixAsciiDigitsIsRefused(string code)
    {
        var (app, clock, user, key) = await StartAsync();
        await using var running = app;

        await app.WithUserAsync(user.Id, async (users, u) =>
        {
            Assert.False(await users.VerifyTwoFactorTokenAsync(u, TokenOptions.DefaultAuthenticatorProvider, code));
            // Still the real provider, and still unused: the right code works after the bad one.
            Assert.True(await users.VerifyTwoFactorTokenAsync(
                u, TokenOptions.DefaultAuthenticatorProvider, Totp.Code(key, clock.GetUtcNow())));
        });
    }

    [Fact]
    public void Base32DecodesRfc4648AndRefusesAnythingElse()
    {
        Assert.Equal("foobar"u8.ToArray(), OneTimeAuthenticatorTokenProvider.Base32Decode("MZXW6YTBOI======"));
        Assert.Equal("foobar"u8.ToArray(), OneTimeAuthenticatorTokenProvider.Base32Decode("mzxw6ytboi"));
        Assert.Equal(Encoding.ASCII.GetBytes("f"), OneTimeAuthenticatorTokenProvider.Base32Decode("MY"));
        Assert.Null(OneTimeAuthenticatorTokenProvider.Base32Decode("MZXW6YTBO1"));
        Assert.Null(OneTimeAuthenticatorTokenProvider.Base32Decode("MZXW 6YTB"));
        Assert.Null(OneTimeAuthenticatorTokenProvider.Base32Decode(""));
        Assert.Null(OneTimeAuthenticatorTokenProvider.Base32Decode(null));
    }
}
