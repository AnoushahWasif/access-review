using System.Net;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Tests.Database;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Auth;

/// <summary>
/// #5: signing in through the company's identity provider. Sign-in endpoints allow 10 requests a minute, so each
/// test stays under.
/// </summary>
public sealed class CompanySignInTests(PostgresFixture postgres) : IDisposable
{
    private const string Email = "lead@example.test";
    private const string Password = AuthTestApp.Password;
    private const string Subject = "company-id-1";
    private const string Site = "https://reviews.example.test/";
    private readonly FakeIdentityProvider _idp = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _idp.Dispose();

    private async Task<AuthTestApp> StartAsync(TestDatabase? db = null) =>
        new(db ?? await (await postgres.CreateDatabaseAsync()).MigrateAsync(), _idp.Install, FakeIdentityProvider.Settings());

    private static Task LinkedAsync(AuthTestApp app, AppUser user, string subject = Subject) =>
        app.WithUserAsync(user.Id, async (users, u) => Assert.True(
            (await users.AddLoginAsync(u, new UserLoginInfo(FakeIdentityProvider.Issuer, subject, null))).Succeeded));

    private static async Task<string> AddressAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("url").GetString()!;
    }

    private static async Task<string> StartSignInAsync(HttpClient browser, string? next = null)
    {
        using var response = await browser.PostJsonAsync("/api/v1/auth/sso/start", new { next }, await browser.CsrfAsync());
        return await AddressAsync(response);
    }

    private static async Task<HttpResponseMessage> LinkAsync(HttpClient browser, string? password, string? code = null) =>
        await browser.PostJsonAsync("/api/v1/auth/sso/link", new { password, code }, await browser.SignedInCsrfAsync());

    /// <summary>Follows the provider's way back and returns the page the person lands on.</summary>
    private static async Task<string> ReturnAsync(HttpClient browser, string callback)
    {
        using var response = await browser.GetAsync(Browsing.Url(callback), Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var landed = response.Headers.Location!.OriginalString;
        Assert.StartsWith(Site, landed, StringComparison.Ordinal);
        return landed[Site.Length..];
    }

    private static async Task<HttpStatusCode> SessionAsync(HttpClient browser)
    {
        using var me = await browser.MeAsync();
        return me.StatusCode;
    }

    [Fact]
    public async Task AfterLinkingOnceTheCompanyAccountSignsInAndThePasswordDoesNot()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email);
        using var browser = app.Browser();
        using var elsewhere = app.Browser();
        await browser.SignInAsync(Email);

        using (var link = await LinkAsync(browser, Password))
        {
            Assert.Equal("account?sso=linked", await ReturnAsync(browser, _idp.Approve(await AddressAsync(link), Subject)));
        }
        using (var me = await browser.MeAsync())
        {
            Assert.True((await me.JsonAsync()).GetProperty("ssoLinked").GetBoolean());
        }

        Assert.Equal("sign-in?sso=done&next=%2Freviews%3Fpage%3D2",
            await ReturnAsync(elsewhere, _idp.Approve(await StartSignInAsync(elsewhere, "/reviews?page=2"), Subject)));
        Assert.Equal(HttpStatusCode.OK, await SessionAsync(elsewhere));

        using var third = app.Browser();
        using var password = await third.LoginAsync(Email, Password);
        Assert.Equal(HttpStatusCode.Unauthorized, password.StatusCode);

        var events = await ChainAsync(app.Db);
        var linked = Assert.Single(events);
        Assert.Equal(("user.sso_linked", user.Id), (linked.Action, linked.TargetId!.Value));
        Assert.DoesNotContain(Subject, linked.Data, StringComparison.Ordinal);
        Assert.True(AuditChain.Verify(events).Valid);
    }

    [Fact]
    public async Task SomeoneWithAnAuthenticatorAppIsStillAskedForACode()
    {
        await using var app = await StartAsync();
        var (admin, key) = await app.CreateUserAsync(Email, Roles.Admin, totp: true);
        await LinkedAsync(app, admin);
        using var browser = app.Browser();

        Assert.Equal("sign-in?sso=totp", await ReturnAsync(browser, _idp.Approve(await StartSignInAsync(browser), Subject)));
        Assert.Equal(HttpStatusCode.Unauthorized, await SessionAsync(browser));

        using var totp = await browser.PostJsonAsync(
            "/api/v1/auth/totp", new { code = Totp.Code(key!, DateTimeOffset.UtcNow) }, await browser.CsrfAsync());
        Assert.Equal(HttpStatusCode.OK, totp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await SessionAsync(browser));
    }

    [Fact]
    public async Task TheSameEmailIsNotEnoughToGetIn()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();

        // The provider vouches for lead@example.test, but nobody here linked that identity.
        Assert.Equal("sign-in?sso=not-linked",
            await ReturnAsync(browser, _idp.Approve(await StartSignInAsync(browser), "someone-else")));

        Assert.Equal(HttpStatusCode.Unauthorized, await SessionAsync(browser));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("locked")]
    [InlineData("admin without an app")]
    public async Task SomeoneWhoMayNotSignInStaysOut(string why)
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email, why.StartsWith("admin", StringComparison.Ordinal) ? Roles.Admin : Roles.Member);
        await LinkedAsync(app, user);
        await app.WithUserAsync(user.Id, async (users, u) =>
        {
            u.DisabledAt = why == "disabled" ? DateTimeOffset.UtcNow : null;
            u.LockoutEnd = why == "locked" ? DateTimeOffset.UtcNow.AddMinutes(10) : null;
            await users.UpdateAsync(u);
        });
        using var browser = app.Browser();

        Assert.Equal("sign-in?sso=failed", await ReturnAsync(browser, _idp.Approve(await StartSignInAsync(browser), Subject)));

        Assert.Equal(HttpStatusCode.Unauthorized, await SessionAsync(browser));
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("nonce")]
    [InlineData("expired")]
    public async Task ATokenThatIsNotForThisSignInIsRefused(string fault)
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email);
        await LinkedAsync(app, user);
        using var browser = app.Browser();
        _idp.Fault = fault;

        Assert.Equal("sign-in?sso=failed", await ReturnAsync(browser, _idp.Approve(await StartSignInAsync(browser), Subject)));

        Assert.Equal(HttpStatusCode.Unauthorized, await SessionAsync(browser));
    }

    [Fact]
    public async Task OnlyTheBrowserThatStartedCanFinish()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email);
        await LinkedAsync(app, user);
        using var attacker = app.Browser();
        using var victim = app.Browser();
        var callback = _idp.Approve(await StartSignInAsync(attacker), Subject);

        // A link sent to someone else would sign them in as the attacker, whose account then sees what they do.
        Assert.Equal("sign-in?sso=failed", await ReturnAsync(victim, callback));
        Assert.Equal(HttpStatusCode.Unauthorized, await SessionAsync(victim));

        Assert.Equal("sign-in?sso=done", await ReturnAsync(attacker, callback));
        // And only once.
        using var again = app.Browser();
        Assert.Equal("sign-in?sso=failed", await ReturnAsync(again, callback));
    }

    [Fact]
    public async Task GivingUpAtTheProviderSaysSo()
    {
        await using var app = await StartAsync();
        using var browser = app.Browser();
        var state = FakeIdentityProvider.Query(await StartSignInAsync(browser, "/reviews"))["state"];

        Assert.Equal("sign-in?sso=cancelled&next=%2Freviews",
            await ReturnAsync(browser, $"{SsoSetup.CallbackPath}?error=access_denied&state={Uri.EscapeDataString(state)}"));
    }

    [Fact]
    public async Task ThePageAskedForMayHoldAnyLetters()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email);
        await LinkedAsync(app, user);
        using var browser = app.Browser();

        Assert.Equal("sign-in?sso=done&next=%2Fpeople%3Fq%3DZo%C3%AB%20Khan%26x",
            await ReturnAsync(browser, _idp.Approve(await StartSignInAsync(browser, "/people?q=Zoë Khan&x"), Subject)));
    }

    [Fact]
    public async Task TheRequestAsksForNothingButTheIdentityAndComesBackToThePublicAddress()
    {
        await using var app = await StartAsync();
        using var browser = app.Browser();

        var address = await StartSignInAsync(browser);

        Assert.StartsWith(FakeIdentityProvider.Issuer + "/authorize?", address, StringComparison.Ordinal);
        var query = FakeIdentityProvider.Query(address);
        Assert.Equal("openid", query["scope"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        // The browser asked localhost for it. The Host header is the client's to choose.
        Assert.Equal(Site + "signin-oidc", query["redirect_uri"]);
        Assert.DoesNotContain(FakeIdentityProvider.Secret, address, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LinkingNeedsThePasswordAndACurrentCode()
    {
        await using var app = await StartAsync();
        var (user, key) = await app.CreateUserAsync(Email, totp: true);
        using var browser = app.Browser();
        await browser.SignInAsync(Email, key);
        var next = Totp.Code(key!, DateTimeOffset.UtcNow.AddSeconds(30));

        foreach (var (password, code) in new (string?, string?)[] { (null, next), (Password, null), ("wrong password here", next), (Password, "000000") })
        {
            using var refused = await LinkAsync(browser, password, code);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        // Two were guesses. The other two said nothing.
        await app.WithUserAsync(user.Id, (_, u) =>
        {
            Assert.Equal(2, u.AccessFailedCount);
            return Task.CompletedTask;
        });

        using var link = await LinkAsync(browser, Password, next);
        Assert.Equal("account?sso=linked", await ReturnAsync(browser, _idp.Approve(await AddressAsync(link), Subject)));
        Assert.Equal(HttpStatusCode.OK, await SessionAsync(browser));

        using var second = await LinkAsync(browser, Password, next);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task ACompanyAccountBelongsToOneLogin()
    {
        await using var app = await StartAsync();
        var (other, _) = await app.CreateUserAsync("other@example.test");
        await LinkedAsync(app, other);
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();
        await browser.SignInAsync(Email);
        using var link = await LinkAsync(browser, Password);

        Assert.Equal("account?sso=taken", await ReturnAsync(browser, _idp.Approve(await AddressAsync(link), Subject)));

        using var me = await browser.MeAsync();
        Assert.False((await me.JsonAsync()).GetProperty("ssoLinked").GetBoolean());
        Assert.Empty(await ChainAsync(app.Db));
    }

    [Fact]
    public async Task ALinkAskedForBeforeTheAccountChangedIsDropped()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email);
        using var browser = app.Browser();
        await browser.SignInAsync(Email);
        using var link = await LinkAsync(browser, Password);
        var callback = _idp.Approve(await AddressAsync(link), Subject);
        await app.WithUserAsync(user.Id, (users, u) => users.UpdateSecurityStampAsync(u));

        Assert.Equal("account?sso=failed", await ReturnAsync(browser, callback));

        await app.WithUserAsync(user.Id, async (users, u) => Assert.Empty(await users.GetLoginsAsync(u)));
    }

    [Fact]
    public async Task AnAdminCanUnlinkSomeoneAndTheirPasswordWorksAgain()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email);
        await LinkedAsync(app, user);
        var (adminUser, key) = await app.CreateUserAsync("admin@example.test", Roles.Admin, totp: true);
        using var admin = app.Browser();
        await admin.SignInAsync("admin@example.test", key);
        var csrf = await admin.SignedInCsrfAsync();

        using (var own = await admin.PostJsonAsync($"/api/v1/users/{adminUser.Id}/sso-unlink", new { }, csrf))
        {
            Assert.Equal(HttpStatusCode.Conflict, own.StatusCode);
        }
        using (var unlinked = await admin.PostJsonAsync($"/api/v1/users/{user.Id}/sso-unlink", new { }, csrf))
        {
            Assert.Equal(HttpStatusCode.OK, unlinked.StatusCode);
            var body = await unlinked.JsonAsync();
            Assert.False(body.GetProperty("user").GetProperty("ssoLinked").GetBoolean());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("setupLink").ValueKind);
        }
        using (var again = await admin.PostJsonAsync($"/api/v1/users/{user.Id}/sso-unlink", new { }, csrf))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        }

        using var browser = app.Browser();
        Assert.Equal("sign-in?sso=not-linked", await ReturnAsync(browser, _idp.Approve(await StartSignInAsync(browser), Subject)));
        await browser.SignInAsync(Email);
        var unlink = Assert.Single(await ChainAsync(app.Db));
        Assert.Equal(("user.sso_unlinked", adminUser.Id), (unlink.Action, unlink.ActorUserId!.Value));
    }

    [Fact]
    public async Task TakingTheSettingAwayBringsPasswordsBack()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        await using (var with = await StartAsync(db))
        {
            var (user, _) = await with.CreateUserAsync(Email);
            await LinkedAsync(with, user);
            using var browser = with.Browser();
            using var methods = await browser.GetAsync(Browsing.Url("/api/v1/auth/methods"), Ct);
            Assert.Equal("Example ID", (await methods.JsonAsync()).GetProperty("sso").GetString());
        }

        await using var without = new AuthTestApp(db);
        using var later = without.Browser();
        using var off = await later.GetAsync(Browsing.Url("/api/v1/auth/methods"), Ct);
        Assert.Null((await off.JsonAsync()).GetProperty("sso").GetString());
        await later.SignInAsync(Email);
    }

    [Fact]
    public async Task AProviderThatIsDownGetsAPlainAnswer()
    {
        await using var app = await StartAsync();
        using var browser = app.Browser();
        _idp.Down = true;

        using var response = await browser.PostJsonAsync("/api/v1/auth/sso/start", new { }, await browser.CsrfAsync());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("Couldn't reach the company sign-in", (await response.JsonAsync()).GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("http://idp.example.test/", "id", "Example", true, "Sso:Authority")]
    [InlineData("https://idp.example.test/?tenant=1", "id", "Example", true, "Sso:Authority")]
    [InlineData("https://login.microsoftonline.com/common/v2.0", "id", "Example", true, "one tenant")]
    [InlineData("https://login.microsoftonline.com/organizations/v2.0", "id", "Example", true, "one tenant")]
    [InlineData(null, "id", "Example", true, "Sso:Authority")]
    [InlineData("https://idp.example.test/", " ", "Example", true, "Sso:ClientId")]
    [InlineData("https://idp.example.test/", "id", null, true, "Sso:Name")]
    [InlineData("https://idp.example.test/", "id", "Example", false, "Sso:ClientSecretPath")]
    public void HalfASettingIsAProblemAndNotOff(string? authority, string? clientId, string? name, bool secret, string expected)
    {
        var settings = new SsoSettings
        {
            Authority = authority is null ? null : new Uri(authority),
            ClientId = clientId,
            Name = name,
            ClientSecretPath = secret ? TestSecondFactorKey.WriteText("a secret") : Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
        };

        Assert.True(settings.IsSet);
        Assert.Contains(expected, Assert.Single(settings.Problems()), StringComparison.Ordinal);
    }

    [Fact]
    public void NothingSetIsOff() => Assert.False(new SsoSettings().IsSet);
}
