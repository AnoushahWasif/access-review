using System.Net;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Web.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Accounts;

/// <summary>
/// #184: an admin, or the reset-totp command, clears someone's authenticator and hands them a
/// link to enrol a new one. Sign-in endpoints allow 10 requests a minute, so each test stays under.
/// </summary>
public sealed class TotpResetTests(PostgresFixture postgres)
{
    private const string Password = AuthTestApp.Password;
    private const string AdminEmail = "admin@example.test";
    private const string MemberEmail = "member@example.test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AuthTestApp> StartAsync() =>
        new(await (await postgres.CreateDatabaseAsync()).MigrateAsync(), services =>
            services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero));

    private static async Task<HttpClient> AdminAsync(AuthTestApp app, string email = AdminEmail)
    {
        var (_, key) = await app.CreateUserAsync(email, Roles.Admin, totp: true);
        var browser = app.Browser();
        await browser.SignInAsync(email, key);
        return browser;
    }

    private static async Task<Guid> IdAsync(HttpClient browser) =>
        (await (await browser.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();

    private static async Task<HttpResponseMessage> ResetAsync(HttpClient admin, Guid id) =>
        await admin.PostJsonAsync($"/api/v1/users/{id}/totp-reset", new { }, await admin.SignedInCsrfAsync());

    private static async Task<string> ResetTokenAsync(HttpClient admin, Guid id)
    {
        using var response = await ResetAsync(admin, id);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return TokenFrom((await response.JsonAsync()).GetProperty("link").GetString()!);
    }

    private static string TokenFrom(string text)
    {
        var start = text.IndexOf("#token=", StringComparison.Ordinal) + "#token=".Length;
        return text[start..].Split('\n', '\r')[0].Trim();
    }

    private static async Task<HttpResponseMessage> PreviewResponseAsync(HttpClient browser, string token) =>
        await browser.PostJsonAsync("/api/v1/invitations/preview", new { token }, await browser.CsrfAsync());

    private static async Task<(string Secret, string Enrolment)> PreviewAsync(HttpClient browser, string token)
    {
        using var preview = await PreviewResponseAsync(browser, token);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var body = await preview.JsonAsync();
        Assert.True(body.GetProperty("reset").GetBoolean());
        Assert.True(body.GetProperty("totpRequired").GetBoolean());
        return (body.GetProperty("totpSecret").GetString()!, body.GetProperty("enrolment").GetString()!);
    }

    private static async Task<HttpResponseMessage> AcceptAsync(
        HttpClient browser, string token, string password, string enrolment, string code) =>
        await browser.PostJsonAsync("/api/v1/invitations/accept",
            new { token, password, enrolment, code }, await browser.CsrfAsync());

    /// <summary>Preview, then accept with a code from the new secret. Fails the test unless it worked.</summary>
    private static async Task<string> EnrolAsync(HttpClient browser, string token)
    {
        var (secret, enrolment) = await PreviewAsync(browser, token);
        using var accepted = await AcceptAsync(browser, token, Password, enrolment, Totp.Code(secret, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("totp_enrolled", (await accepted.JsonAsync()).GetProperty("status").GetString());
        return secret;
    }

    private static async Task<HttpResponseMessage> TotpAsync(HttpClient browser, string key) =>
        // The next step: the enrolment code used up the current one (#31).
        await browser.PostJsonAsync("/api/v1/auth/totp",
            new { code = Totp.Code(key, DateTimeOffset.UtcNow.AddSeconds(30)) }, await browser.CsrfAsync());

    private static async Task<AppUser> ReloadAsync(AuthTestApp app, Guid id)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>().FindByIdAsync(id.ToString()))!;
    }

    private static async Task<(int ExitCode, string Output)> CommandAsync(AuthTestApp app, params string[] args)
    {
        using var output = new StringWriter();
        var exitCode = await ResetTotpCommand.RunAsync(app.Services, args, output, Ct);
        return (exitCode, output.ToString());
    }

    [Fact]
    public async Task AResetEndsTheirSessionAndTheLinkEnrolsANewApp()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, oldKey) = await app.CreateUserAsync(MemberEmail, totp: true);
        using var memberBrowser = app.Browser();
        await memberBrowser.SignInAsync(MemberEmail, oldKey);

        var token = await ResetTokenAsync(admin, member.Id);

        using (var ended = await memberBrowser.MeAsync())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
        }
        Assert.False((await ReloadAsync(app, member.Id)).TwoFactorEnabled);
        await app.WithUserAsync(member.Id, async (users, u) => Assert.Null(await users.GetAuthenticatorKeyAsync(u)));

        using var browser = app.Browser();
        var newKey = await EnrolAsync(browser, token);

        using (var login = await browser.LoginAsync(MemberEmail, Password))
        {
            Assert.Equal("totp_required", (await login.JsonAsync()).GetProperty("status").GetString());
        }
        using (var old = await TotpAsync(browser, oldKey!))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        }
        using var signedIn = await TotpAsync(browser, newKey);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
    }

    [Fact]
    public async Task AnAdminWhoseTotpWasResetCannotSignInUntilTheyEnrol()
    {
        await using var app = await StartAsync();
        using var first = await AdminAsync(app, "first@example.test");
        Guid secondId;
        using (var second = await AdminAsync(app, "second@example.test"))
        {
            secondId = await IdAsync(second);
        }

        var token = await ResetTokenAsync(first, secondId);

        using var browser = app.Browser();
        using (var refused = await browser.LoginAsync("second@example.test", Password))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }
        var newKey = await EnrolAsync(browser, token);
        Assert.Equal(Roles.Admin, (await ReloadAsync(app, secondId)).Role);
        using (await browser.LoginAsync("second@example.test", Password))
        {
        }
        using var signedIn = await TotpAsync(browser, newKey);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
    }

    [Fact]
    public async Task AnAdminCannotResetThemselves()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var adminId = await IdAsync(admin);

        using var response = await ResetAsync(admin, adminId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.True((await ReloadAsync(app, adminId)).TwoFactorEnabled);
        Assert.Empty(await ChainAsync(app.Db));
    }

    [Fact]
    public async Task AnUnknownUserIs404()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var response = await ResetAsync(admin, Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await ChainAsync(app.Db));
    }

    [Fact]
    public async Task OldRecoveryCodesStopWorking()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync(MemberEmail, totp: true);
        await app.WithUserAsync(member.Id, (users, u) => users.GenerateNewTwoFactorRecoveryCodesAsync(u, 5));

        await ResetTokenAsync(admin, member.Id);

        await app.WithUserAsync(member.Id, async (users, u) => Assert.Equal(0, await users.CountRecoveryCodesAsync(u)));
    }

    [Fact]
    public async Task TheLinkNeedsTheAccountsPasswordAndWrongOnesCount()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync(MemberEmail, totp: true);
        var token = await ResetTokenAsync(admin, member.Id);
        using var browser = app.Browser();
        var (secret, enrolment) = await PreviewAsync(browser, token);
        var code = Totp.Code(secret, DateTimeOffset.UtcNow);

        foreach (var wrong in new[] { "not the password at all", "", new string('x', 10_000) })
        {
            using var response = await AcceptAsync(browser, token, wrong, enrolment, code);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        var after = await ReloadAsync(app, member.Id);
        Assert.False(after.TwoFactorEnabled);
        Assert.Equal(3, after.AccessFailedCount);

        using (var accepted = await AcceptAsync(browser, token, Password, enrolment, code))
        {
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        Assert.Equal(0, (await ReloadAsync(app, member.Id)).AccessFailedCount);
    }

    [Fact]
    public async Task AWrongCodeLeavesTheLinkUsableAndItWorksOnce()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync(MemberEmail, totp: true);
        var token = await ResetTokenAsync(admin, member.Id);
        using var browser = app.Browser();

        var (secret, enrolment) = await PreviewAsync(browser, token);
        var right = Totp.Code(secret, DateTimeOffset.UtcNow);
        using (var wrong = await AcceptAsync(browser, token, Password, enrolment, right == "000000" ? "111111" : "000000"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        }
        Assert.False((await ReloadAsync(app, member.Id)).TwoFactorEnabled);

        using (var accepted = await AcceptAsync(browser, token, Password, enrolment, right))
        {
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        using var again = await AcceptAsync(browser, token, Password, enrolment,
            Totp.Code(secret, DateTimeOffset.UtcNow.AddSeconds(30)));
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task ANewerResetMakesTheOlderLinkUnusable()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync(MemberEmail, totp: true);
        var older = await ResetTokenAsync(admin, member.Id);
        var newer = await ResetTokenAsync(admin, member.Id);
        using var browser = app.Browser();

        using (var preview = await PreviewResponseAsync(browser, older))
        {
            Assert.Equal(HttpStatusCode.NotFound, preview.StatusCode);
        }
        await EnrolAsync(browser, newer);
    }

    [Fact]
    public async Task ADisabledUsersLinkCannotBeUsed()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync(MemberEmail, totp: true);
        var token = await ResetTokenAsync(admin, member.Id);
        await app.WithUserAsync(member.Id, async (users, u) =>
        {
            u.DisabledAt = DateTimeOffset.UtcNow;
            await users.UpdateAsync(u);
        });
        using var browser = app.Browser();

        var (secret, enrolment) = await PreviewAsync(browser, token);
        using var response = await AcceptAsync(browser, token, Password, enrolment, Totp.Code(secret, DateTimeOffset.UtcNow));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False((await ReloadAsync(app, member.Id)).TwoFactorEnabled);
    }

    [Fact]
    public async Task AResetLinkNeverCreatesAnAccount()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync(MemberEmail, totp: true);
        var token = await ResetTokenAsync(admin, member.Id);
        using var browser = app.Browser();

        await EnrolAsync(browser, token);

        await using var scope = app.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        Assert.Equal(2, await users.Users.CountAsync(Ct));
    }

    [Fact]
    public async Task ResetAndEnrolmentAreAuditedWithTheActorAndNoToken()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var adminId = await IdAsync(admin);
        var (member, _) = await app.CreateUserAsync(MemberEmail, totp: true);
        var token = await ResetTokenAsync(admin, member.Id);
        using var browser = app.Browser();
        await EnrolAsync(browser, token);

        var events = await ChainAsync(app.Db);

        string[] actions = ["invitation.created", "user.totp_reset", "user.totp_enrolled", "user.recovery_codes_made"];
        Assert.Equal(actions, events.Select(e => e.Action));
        Assert.Equal((adminId, member.Id), (events[1].ActorUserId!.Value, events[1].TargetId!.Value));
        Assert.Equal((member.Id, member.Id), (events[2].ActorUserId!.Value, events[2].TargetId!.Value));
        Assert.DoesNotContain(token, string.Join(' ', events.Select(e => e.Data)), StringComparison.Ordinal);
        Assert.True(AuditChain.Verify(events).Valid);
    }

    [Fact]
    public async Task TheCommandResetsAnAdminWhoseKeyNoLongerDecrypts()
    {
        await using var app = await StartAsync();
        Guid adminId;
        using (var admin = await AdminAsync(app))
        {
            adminId = await IdAsync(admin);
        }
        // What a lost or replaced key file looks like from here: a sealed value nothing can open.
        await app.WithUserAsync(adminId, (users, u) => users.SetAuthenticationTokenAsync(
            u, "[AspNetUserStore]", "AuthenticatorKey", "v1:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));

        var (exitCode, output) = await CommandAsync(app, "reset-totp", "--email", AdminEmail);

        Assert.Equal(ResetTotpCommand.Ok, exitCode);
        Assert.Contains("https://reviews.example.test/accept#token=", output, StringComparison.Ordinal);
        using var browser = app.Browser();
        var newKey = await EnrolAsync(browser, TokenFrom(output));
        using (await browser.LoginAsync(AdminEmail, Password))
        {
        }
        using var signedIn = await TotpAsync(browser, newKey);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.Null((await ChainAsync(app.Db)).Single(e => e.Action == "user.totp_reset").ActorUserId);
    }

    [Theory]
    [InlineData("reset-totp")]
    [InlineData("reset-totp --email")]
    [InlineData("reset-totp --email not-an-email")]
    [InlineData("reset-totp --email a@example.test extra")]
    public async Task TheCommandNeedsExactlyOneEmail(string line)
    {
        await using var app = await StartAsync();

        var (exitCode, _) = await CommandAsync(app, line.Split(' '));

        Assert.Equal(ResetTotpCommand.Usage, exitCode);
    }

    [Fact]
    public async Task TheCommandRefusesAnUnknownEmailAndWritesNothing()
    {
        await using var app = await StartAsync();

        var (exitCode, output) = await CommandAsync(app, "reset-totp", "--email", "nobody@example.test");

        Assert.Equal(ResetTotpCommand.Refused, exitCode);
        Assert.Contains("no account", output, StringComparison.Ordinal);
        Assert.Empty(await ChainAsync(app.Db));
    }
}
