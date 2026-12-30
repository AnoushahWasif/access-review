using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Tests.Database;
using AccessReview.Web.Accounts;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Auth;

/// <summary>#241: joining with the company account, and what someone without a password does when they need one.</summary>
public sealed class CompanyJoinTests(PostgresFixture postgres) : IDisposable
{
    private const string Email = "new@example.test";
    private const string Subject = "company-id-7";
    private const string Site = "https://reviews.example.test/";
    private readonly FakeIdentityProvider _idp = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _idp.Dispose();

    private async Task<AuthTestApp> StartAsync(TestDatabase? db = null) =>
        new(db ?? await (await postgres.CreateDatabaseAsync()).MigrateAsync(), _idp.Install, FakeIdentityProvider.Settings());

    private static async Task<string> InviteAsync(AuthTestApp app, string role = Roles.Member, string email = Email)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var transaction = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.BeginTransactionAsync(Ct);
        var issued = await scope.ServiceProvider.GetRequiredService<InvitationService>()
            .IssueAsync(email, role, createdBy: null, InvitationService.InvitationLifetime, Ct);
        await transaction.CommitAsync(Ct);
        return Token(issued.Link.OriginalString);
    }

    private static string Token(string link) => link[(link.IndexOf("#token=", StringComparison.Ordinal) + "#token=".Length)..];

    private static async Task<HttpResponseMessage> StartJoinAsync(HttpClient browser, string token) =>
        await browser.PostJsonAsync("/api/v1/invitations/sso", new { token }, await browser.CsrfAsync());

    private async Task<string> CallbackAsync(HttpClient browser, string token, string subject = Subject)
    {
        using var response = await StartJoinAsync(browser, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _idp.Approve((await response.JsonAsync()).GetProperty("url").GetString()!, subject);
    }

    private static async Task<string> ReturnAsync(HttpClient browser, string callback)
    {
        using var response = await browser.GetAsync(Browsing.Url(callback), Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString[Site.Length..];
    }

    private async Task<Guid> JoinAsync(AuthTestApp app, HttpClient browser, string role = Roles.Member)
    {
        Assert.Equal("sign-in?sso=done", await ReturnAsync(browser, await CallbackAsync(browser, await InviteAsync(app, role))));
        using var me = await browser.MeAsync();
        return (await me.JsonAsync()).GetProperty("id").GetGuid();
    }

    private static async Task<HttpClient> AdminAsync(AuthTestApp app)
    {
        var (_, key) = await app.CreateUserAsync("admin@example.test", Roles.Admin, totp: true);
        var browser = app.Browser();
        await browser.SignInAsync("admin@example.test", key);
        return browser;
    }

    private static async Task<HttpResponseMessage> PromoteAsync(HttpClient admin, Guid id, string csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, Browsing.Url($"/api/v1/users/{id}"))
        {
            Content = JsonContent.Create(new { role = Roles.Admin }),
        };
        request.Headers.Add("X-XSRF-TOKEN", csrf);
        return await admin.SendAsync(request, Ct);
    }

    private static async Task<HttpResponseMessage> AcceptAsync(HttpClient browser, string token, string password)
    {
        using var preview = await browser.PostJsonAsync("/api/v1/invitations/preview", new { token }, await browser.CsrfAsync());
        var body = await preview.JsonAsync();
        Assert.True(body.GetProperty("reset").GetBoolean());
        Assert.True(body.GetProperty("setsPassword").GetBoolean());
        return await browser.PostJsonAsync("/api/v1/invitations/accept", new
        {
            token,
            password,
            enrolment = body.GetProperty("enrolment").GetString(),
            code = Totp.Code(body.GetProperty("totpSecret").GetString()!, DateTimeOffset.UtcNow),
        }, await browser.CsrfAsync());
    }

    [Theory]
    [InlineData(Roles.Member)]
    [InlineData(Roles.Auditor)]
    public async Task AnInvitationIsUsedUpByJoiningAndTheCompanyAccountSignsInAfterwards(string role)
    {
        await using var app = await StartAsync();
        var token = await InviteAsync(app, role);
        using var browser = app.Browser();

        Assert.Equal("sign-in?sso=done", await ReturnAsync(browser, await CallbackAsync(browser, token)));

        using (var me = await browser.MeAsync())
        {
            var body = await me.JsonAsync();
            Assert.Equal((Email, role, true), (body.GetProperty("email").GetString(), body.GetProperty("role").GetString(),
                body.GetProperty("ssoLinked").GetBoolean()));
        }
        using (var again = await StartJoinAsync(browser, token))
        {
            Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        }
        using var elsewhere = app.Browser();
        using var start = await elsewhere.PostJsonAsync("/api/v1/auth/sso/start", new { }, await elsewhere.CsrfAsync());
        Assert.Equal("sign-in?sso=done", await ReturnAsync(elsewhere,
            _idp.Approve((await start.JsonAsync()).GetProperty("url").GetString()!, Subject)));

        var events = await ChainAsync(app.Db);
        Assert.Equal(["invitation.created", "invitation.accepted", "user.sso_linked"], events.Select(e => e.Action));
        Assert.All(events, e => Assert.DoesNotContain(Subject, e.Data, StringComparison.Ordinal));
        Assert.True(AuditChain.Verify(events).Valid);
    }

    [Fact]
    public async Task AnAdminInvitationStillNeedsAPassword()
    {
        await using var app = await StartAsync();
        var token = await InviteAsync(app, Roles.Admin);
        using var browser = app.Browser();

        using var refused = await StartJoinAsync(browser, token);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task ACompanyAccountInUseIsRefusedAndTheInvitationStillWorks()
    {
        await using var app = await StartAsync();
        var (other, _) = await app.CreateUserAsync("other@example.test");
        await app.WithUserAsync(other.Id, async (users, u) => Assert.True(
            (await users.AddLoginAsync(u, new UserLoginInfo(FakeIdentityProvider.Issuer, Subject, null))).Succeeded));
        var token = await InviteAsync(app);
        using var browser = app.Browser();

        Assert.Equal("accept?sso=taken", await ReturnAsync(browser, await CallbackAsync(browser, token)));
        using (var me = await browser.MeAsync())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
        }

        Assert.Equal("sign-in?sso=done", await ReturnAsync(browser, await CallbackAsync(browser, token, "their-own-id")));
    }

    [Fact]
    public async Task AnInvitationRevokedDuringTheTripMakesNoAccount()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var token = await InviteAsync(app);
        using var browser = app.Browser();
        var callback = await CallbackAsync(browser, token);
        var csrf = await admin.SignedInCsrfAsync();
        using (var pending = await admin.GetAsync(Browsing.Url("/api/v1/invitations"), Ct))
        {
            var id = Assert.Single((await pending.JsonAsync()).EnumerateArray()).GetProperty("id").GetGuid();
            using var revoked = await admin.PostJsonAsync($"/api/v1/invitations/{id}/revoke", new { }, csrf);
            Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        }

        Assert.Equal("accept?sso=unusable", await ReturnAsync(browser, callback));

        using var users = await admin.GetAsync(Browsing.Url("/api/v1/users"), Ct);
        Assert.Single((await users.JsonAsync()).EnumerateArray());
    }

    [Fact]
    public async Task TwoTripsWithOneInvitationMakeOneAccount()
    {
        await using var app = await StartAsync();
        var token = await InviteAsync(app);
        using var first = app.Browser();
        using var second = app.Browser();
        var firstCallback = await CallbackAsync(first, token, "id-a");
        var secondCallback = await CallbackAsync(second, token, "id-b");

        var landed = await Task.WhenAll(ReturnAsync(first, firstCallback), ReturnAsync(second, secondCallback));

        Assert.Equal(["accept?sso=unusable", "sign-in?sso=done"], landed.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OnlyTheBrowserThatStartedCanJoinAndGivingUpKeepsTheInvitation()
    {
        await using var app = await StartAsync();
        var token = await InviteAsync(app);
        using var attacker = app.Browser();
        using var victim = app.Browser();

        Assert.Equal("accept?sso=failed", await ReturnAsync(victim, await CallbackAsync(attacker, token)));

        using var started = await StartJoinAsync(victim, token);
        var state = FakeIdentityProvider.Query((await started.JsonAsync()).GetProperty("url").GetString()!)["state"];
        Assert.Equal("accept?sso=cancelled", await ReturnAsync(victim,
            $"{SsoSetup.CallbackPath}?error=access_denied&state={Uri.EscapeDataString(state)}"));
        Assert.Equal("sign-in?sso=done", await ReturnAsync(victim, await CallbackAsync(victim, token)));
    }

    [Fact]
    public async Task UnlinkingSomeoneWithoutAPasswordGivesALinkToSetOne()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        using var browser = app.Browser();
        var id = await JoinAsync(app, browser);

        using var unlinked = await admin.PostJsonAsync($"/api/v1/users/{id}/sso-unlink", new { }, await admin.SignedInCsrfAsync());
        Assert.Equal(HttpStatusCode.OK, unlinked.StatusCode);
        var body = await unlinked.JsonAsync();
        Assert.False(body.GetProperty("user").GetProperty("hasPassword").GetBoolean());
        var token = Token(body.GetProperty("setupLink").GetProperty("link").GetString()!);

        using var fresh = app.Browser();
        using (var weak = await AcceptAsync(fresh, token, "short"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        }
        using (var set = await AcceptAsync(fresh, token, AuthTestApp.Password))
        {
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }
        using var login = await fresh.LoginAsync(Email, AuthTestApp.Password);
        Assert.Equal("totp_required", (await login.JsonAsync()).GetProperty("status").GetString());
        var enrolled = Assert.Single(await ChainAsync(app.Db), e => e.Action == "user.totp_enrolled");
        using var data = JsonDocument.Parse(enrolled.Data);
        Assert.True(data.RootElement.GetProperty("passwordSet").GetBoolean());
    }

    [Fact]
    public async Task SomeoneWithoutAPasswordCanBecomeAnAdminOnceTheySetOneAndAnApp()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        using var browser = app.Browser();
        var id = await JoinAsync(app, browser);
        var csrf = await admin.SignedInCsrfAsync();

        using (var early = await PromoteAsync(admin, id, csrf))
        {
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        }
        using var reset = await admin.PostJsonAsync($"/api/v1/users/{id}/totp-reset", new { }, csrf);
        var token = Token((await reset.JsonAsync()).GetProperty("link").GetString()!);
        using var fresh = app.Browser();
        using (var set = await AcceptAsync(fresh, token, AuthTestApp.Password))
        {
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }
        // Still linked, so the new password alone opens nothing.
        using (var login = await fresh.LoginAsync(Email, AuthTestApp.Password))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }
        using var promoted = await PromoteAsync(admin, id, csrf);
        Assert.Equal(HttpStatusCode.OK, promoted.StatusCode);
    }

    [Fact]
    public async Task WithTheSettingGoneAResetLinkLetsThemBackIn()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        Guid id;
        await using (var with = await StartAsync(db))
        {
            using var browser = with.Browser();
            id = await JoinAsync(with, browser);
        }

        await using var without = new AuthTestApp(db);
        using var locked = without.Browser();
        using (var login = await locked.LoginAsync(Email, AuthTestApp.Password))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }
        using var admin = await AdminAsync(without);
        using var reset = await admin.PostJsonAsync($"/api/v1/users/{id}/totp-reset", new { }, await admin.SignedInCsrfAsync());
        using var set = await AcceptAsync(
            locked, Token((await reset.JsonAsync()).GetProperty("link").GetString()!), AuthTestApp.Password);
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        using var again = await locked.LoginAsync(Email, AuthTestApp.Password);
        Assert.Equal("totp_required", (await again.JsonAsync()).GetProperty("status").GetString());
    }
}
