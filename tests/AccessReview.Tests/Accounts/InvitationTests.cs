using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Web.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Accounts;

public sealed class InvitationTests(PostgresFixture postgres)
{
    private const string PublicUrl = "https://reviews.example.test";
    private const string Password = AuthTestApp.Password;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AuthTestApp> StartAsync() =>
        new(await (await postgres.CreateDatabaseAsync()).MigrateAsync());

    private static async Task<(int ExitCode, string Output)> BootstrapAsync(AuthTestApp app, string email)
    {
        using var output = new StringWriter();
        var exitCode = await BootstrapAdminCommand.RunAsync(app.Services, ["bootstrap-admin", "--email", email], output, Ct);
        return (exitCode, output.ToString());
    }

    private static string TokenFrom(string text)
    {
        var start = text.IndexOf("#token=", StringComparison.Ordinal) + "#token=".Length;
        return text[start..].Split('\n', '\r', '"')[0].Trim();
    }

    private static async Task<HttpResponseMessage> PreviewAsync(HttpClient browser, string token) =>
        await browser.PostJsonAsync("/api/v1/invitations/preview", new { token }, await browser.CsrfAsync());

    private static async Task<HttpResponseMessage> AcceptAsync(
        HttpClient browser, string token, string password, string? enrolment = null, string? code = null) =>
        await browser.PostJsonAsync("/api/v1/invitations/accept", new { token, password, enrolment, code }, await browser.CsrfAsync());

    /// <summary>Preview, then accept with a code from the secret the server picked, like the setup page will.</summary>
    private static async Task<(HttpResponseMessage Response, string Secret, string Code)> AcceptWithTotpAsync(
        HttpClient browser, string token, string password = Password)
    {
        using var preview = await PreviewAsync(browser, token);
        var body = await preview.JsonAsync();
        var secret = body.GetProperty("totpSecret").GetString()!;
        var code = Totp.Code(secret, DateTimeOffset.UtcNow);
        var response = await AcceptAsync(browser, token, password, body.GetProperty("enrolment").GetString(), code);
        return (response, secret, code);
    }

    private static async Task<HttpClient> SignedInAdminAsync(AuthTestApp app, string email = "admin@example.test")
    {
        var (_, key) = await app.CreateUserAsync(email, Roles.Admin, totp: true);
        var browser = app.Browser();
        using (await browser.LoginAsync(email, Password))
        {
        }
        using var totp = await browser.PostJsonAsync("/api/v1/auth/totp",
            new { code = Totp.Code(key!, DateTimeOffset.UtcNow) }, await browser.CsrfAsync());
        Assert.Equal(HttpStatusCode.OK, totp.StatusCode);
        return browser;
    }

    private static async Task<HttpResponseMessage> InviteAsync(HttpClient admin, string email, string role) =>
        await admin.PostJsonAsync("/api/v1/invitations", new { email, role }, await admin.SignedInCsrfAsync());

    [Fact]
    public async Task BootstrapGivesOneSetupLinkThenTheAdminSignsInWithTotp()
    {
        await using var app = await StartAsync();

        var (exitCode, output) = await BootstrapAsync(app, "first@example.test");
        Assert.Equal(BootstrapAdminCommand.Ok, exitCode);
        Assert.Contains($"{PublicUrl}/accept#token=", output, StringComparison.Ordinal);
        var (again, againOutput) = await BootstrapAsync(app, "first@example.test");
        Assert.Equal(BootstrapAdminCommand.Refused, again);
        Assert.Contains("still valid", againOutput, StringComparison.Ordinal);

        using var browser = app.Browser();
        using (var preview = await PreviewAsync(browser, TokenFrom(output)))
        {
            var body = await preview.JsonAsync();
            Assert.Equal("first@example.test", body.GetProperty("email").GetString());
            Assert.True(body.GetProperty("totpRequired").GetBoolean());
        }
        var (accepted, secret, enrolledWith) = await AcceptWithTotpAsync(browser, TokenFrom(output));
        using (accepted)
        {
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }

        using (var login = await browser.LoginAsync("first@example.test", Password))
        {
            Assert.Equal("totp_required", (await login.JsonAsync()).GetProperty("status").GetString());
        }
        // The code that enrolled the app is used up (#31); the app's next code signs in.
        using (var reused = await browser.PostJsonAsync("/api/v1/auth/totp",
                   new { code = enrolledWith }, await browser.CsrfAsync()))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, reused.StatusCode);
        }
        using (var totp = await browser.PostJsonAsync("/api/v1/auth/totp",
                   new { code = Totp.Code(secret, DateTimeOffset.UtcNow.AddSeconds(30)) }, await browser.CsrfAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, totp.StatusCode);
        }
        using var me = await browser.MeAsync();
        Assert.Equal(Roles.Admin, (await me.JsonAsync()).GetProperty("role").GetString());

        // Users exist now, so bootstrap is refused for good.
        var (afterSetup, refusal) = await BootstrapAsync(app, "someone-else@example.test");
        Assert.Equal(BootstrapAdminCommand.Refused, afterSetup);
        Assert.Contains("already has users", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExpiredSetupLinkCanBeReplaced()
    {
        await using var app = await StartAsync();
        var db = app.Db;
        await BootstrapAsync(app, "first@example.test");
        await using (var connection = await db.OpenAsAppAsync())
        await using (var expire = new NpgsqlCommand("UPDATE invitations SET expires_at = now() - interval '1 minute'", connection))
        {
            await expire.ExecuteNonQueryAsync(Ct);
        }

        var (exitCode, output) = await BootstrapAsync(app, "first@example.test");

        Assert.Equal(BootstrapAdminCommand.Ok, exitCode);
        Assert.Contains("#token=", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BootstrapNeedsAnEmail()
    {
        await using var app = await StartAsync();
        using var output = new StringWriter();

        var exitCode = await BootstrapAdminCommand.RunAsync(app.Services, ["bootstrap-admin"], output, Ct);

        Assert.Equal(BootstrapAdminCommand.Usage, exitCode);
    }

    [Fact]
    public async Task AnAdminSetupWithoutTotpIsRefusedAndTheLinkStillWorks()
    {
        await using var app = await StartAsync();
        var token = TokenFrom((await BootstrapAsync(app, "first@example.test")).Output);
        using var browser = app.Browser();

        using (var noTotp = await AcceptAsync(browser, token, Password))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noTotp.StatusCode);
        }
        using (var preview = await PreviewAsync(browser, token))
        {
            var body = await preview.JsonAsync();
            var code = Totp.Code(body.GetProperty("totpSecret").GetString()!, DateTimeOffset.UtcNow);
            var wrong = code == "000000" ? "111111" : "000000";
            using var wrongCode = await AcceptAsync(browser, token, Password, body.GetProperty("enrolment").GetString(), wrong);
            Assert.Equal(HttpStatusCode.BadRequest, wrongCode.StatusCode);
        }

        var (accepted, _, _) = await AcceptWithTotpAsync(browser, token);
        using (accepted)
        {
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }
    }

    [Fact]
    public async Task AnEnrolmentSealedForOneInvitationDoesNotWorkForAnother()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        using var first = await InviteAsync(admin, "one@example.test", Roles.Admin);
        using var second = await InviteAsync(admin, "two@example.test", Roles.Admin);
        var firstToken = TokenFrom((await first.JsonAsync()).GetProperty("link").GetString()!);
        var secondToken = TokenFrom((await second.JsonAsync()).GetProperty("link").GetString()!);
        using var browser = app.Browser();

        using var preview = await PreviewAsync(browser, firstToken);
        var body = await preview.JsonAsync();
        using var swapped = await AcceptAsync(browser, secondToken, Password,
            body.GetProperty("enrolment").GetString(), Totp.Code(body.GetProperty("totpSecret").GetString()!, DateTimeOffset.UtcNow));

        Assert.Equal(HttpStatusCode.BadRequest, swapped.StatusCode);
    }

    [Fact]
    public async Task IssuingAndAcceptingAreAuditedAndTheTokenNeverIs()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        var adminId = (await (await admin.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();
        using var invite = await InviteAsync(admin, "dev@example.test", Roles.Member);
        var token = TokenFrom((await invite.JsonAsync()).GetProperty("link").GetString()!);
        using var browser = app.Browser();

        using (var weak = await AcceptAsync(browser, token, "short"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        }
        using (var good = await AcceptAsync(browser, token, Password))
        {
            Assert.Equal(HttpStatusCode.Created, good.StatusCode);
        }

        // The failed attempt rolled back with its transaction, so it left nothing.
        var events = await ChainAsync(app.Db);
        Assert.Equal(2, events.Count);
        var (created, accepted) = (events[0], events[1]);
        Assert.Equal(("invitation.created", adminId), (created.Action, created.ActorUserId!.Value));
        Assert.Equal("invitation.accepted", accepted.Action);
        Assert.Equal(created.TargetId, accepted.TargetId);
        var newUserId = JsonDocument.Parse(accepted.Data).RootElement.GetProperty("userId").GetGuid();
        Assert.Equal(newUserId, accepted.ActorUserId);
        // The log can never be edited, so neither the token nor the email goes in it (#52).
        Assert.Equal(Roles.Member, JsonDocument.Parse(created.Data).RootElement.GetProperty("role").GetString());
        Assert.All(events, e => Assert.DoesNotContain(token, e.Data, StringComparison.Ordinal));
        Assert.All(events, e => Assert.DoesNotContain("dev@example.test", e.Data, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BootstrapIsAuditedWithNoActorAndARefusedRunWritesNothing()
    {
        await using var app = await StartAsync();

        var (first, _) = await BootstrapAsync(app, "admin@example.test");
        var (second, _) = await BootstrapAsync(app, "admin@example.test");

        Assert.Equal((BootstrapAdminCommand.Ok, BootstrapAdminCommand.Refused), (first, second));
        var created = Assert.Single(await ChainAsync(app.Db));
        Assert.Equal("invitation.created", created.Action);
        Assert.Null(created.ActorUserId);
    }

    [Fact]
    public async Task AWeakPasswordKeepsTheLinkUsable()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        using var invite = await InviteAsync(admin, "dev@example.test", Roles.Member);
        var token = TokenFrom((await invite.JsonAsync()).GetProperty("link").GetString()!);
        using var browser = app.Browser();

        // Split so the secret scanner doesn't read "token, <12 characters>" as a credential.
        var common = "qwerty" + "123456";
        using var weak = await AcceptAsync(browser, token, common);
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.True((await weak.JsonAsync()).GetProperty("errors").TryGetProperty("PasswordTooCommon", out _));

        using var good = await AcceptAsync(browser, token, Password);
        Assert.Equal(HttpStatusCode.Created, good.StatusCode);
        using var login = await browser.LoginAsync("dev@example.test", Password);
        Assert.Equal("signed_in", (await login.JsonAsync()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task ALinkWorksOnceEvenWhenUsedTwiceAtTheSameMoment()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        using var invite = await InviteAsync(admin, "dev@example.test", Roles.Member);
        var token = TokenFrom((await invite.JsonAsync()).GetProperty("link").GetString()!);
        using var one = app.Browser();
        using var two = app.Browser();

        var responses = await Task.WhenAll(AcceptAsync(one, token, Password), AcceptAsync(two, token, Password));

        Assert.Equal(
            new[] { HttpStatusCode.Created, HttpStatusCode.NotFound },
            responses.Select(r => r.StatusCode).Order());
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task UnknownUsedAndExpiredLinksLookTheSame()
    {
        await using var app = await StartAsync();
        var db = app.Db;
        using var admin = await SignedInAdminAsync(app);
        using var used = await InviteAsync(admin, "used@example.test", Roles.Member);
        using var expired = await InviteAsync(admin, "late@example.test", Roles.Member);
        var usedToken = TokenFrom((await used.JsonAsync()).GetProperty("link").GetString()!);
        var expiredToken = TokenFrom((await expired.JsonAsync()).GetProperty("link").GetString()!);
        using var browser = app.Browser();
        using (await AcceptAsync(browser, usedToken, Password))
        {
        }
        await using (var connection = await db.OpenAsAppAsync())
        await using (var expire = new NpgsqlCommand(
            "UPDATE invitations SET expires_at = now() - interval '1 minute' WHERE email = 'late@example.test'", connection))
        {
            await expire.ExecuteNonQueryAsync(Ct);
        }

        var answers = new List<string>();
        foreach (var token in new[] { usedToken, expiredToken, InvitationToken.New(), "not-a-token" })
        {
            using var response = await PreviewAsync(browser, token);
            var body = await response.JsonAsync();
            answers.Add($"{(int)response.StatusCode} {body.GetProperty("title")} {body.GetProperty("detail")}");
        }

        Assert.Single(answers.Distinct());
        Assert.StartsWith("404 ", answers[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyTheTokensHashIsStored()
    {
        await using var app = await StartAsync();
        var db = app.Db;
        var token = TokenFrom((await BootstrapAsync(app, "first@example.test")).Output);

        await using var connection = await db.OpenAsAppAsync();
        await using var command = new NpgsqlCommand("SELECT token_hash, row_to_json(invitations)::text FROM invitations", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));

        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(token)), (byte[])reader[0]);
        Assert.DoesNotContain(token, reader.GetString(1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyAdminsInvite()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync("member@example.test");
        using var member = app.Browser();
        using (await member.LoginAsync("member@example.test", Password))
        {
        }
        using var anonymous = app.Browser();

        using var asMember = await InviteAsync(member, "x@example.test", Roles.Admin);
        using var asNobody = await anonymous.PostJsonAsync(
            "/api/v1/invitations", new { email = "x@example.test", role = Roles.Admin }, await anonymous.CsrfAsync());

        Assert.Equal(HttpStatusCode.Forbidden, asMember.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, asNobody.StatusCode);
    }

    [Fact]
    public async Task InviteLinksUseThePublicUrlNotTheHostHeader()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        admin.DefaultRequestHeaders.Host = "attacker.example";

        using var invite = await InviteAsync(admin, "dev@example.test", Roles.Member);

        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);
        Assert.StartsWith($"{PublicUrl}/accept#token=",
            (await invite.JsonAsync()).GetProperty("link").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvitingAnExistingEmailIsAConflict()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);

        using var invite = await InviteAsync(admin, "admin@example.test", Roles.Member);

        Assert.Equal(HttpStatusCode.Conflict, invite.StatusCode);
    }

    [Theory]
    [InlineData("http://reviews.example.test")]
    [InlineData("https://reviews.example.test/?next=x")]
    [InlineData("/relative")]
    public async Task StartupRefusesABadPublicUrl(string publicUrl)
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        using var logs = new LogCapture();
        await using var app = new AuthTestApp(
            db, services => services.AddSingleton<ILoggerProvider>(logs), [("App:PublicUrl", publicUrl)]);

        Assert.ThrowsAny<Exception>(() => app.Browser());

        // Not from the thrown exception: the test host can surface an ObjectDisposedException
        // instead when the app disposes itself first (#43). The host logs the real reason before that.
        Assert.Contains("App:PublicUrl", logs.Errors, StringComparison.Ordinal);
    }
}
