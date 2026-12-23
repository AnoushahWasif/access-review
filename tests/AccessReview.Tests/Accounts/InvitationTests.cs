using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Web.Accounts;
using Microsoft.EntityFrameworkCore;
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

    private static async Task<JsonElement> PendingAsync(HttpClient admin)
    {
        using var response = await admin.GetAsync(Browsing.Url("/api/v1/invitations"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.JsonAsync();
    }

    private static Guid IdOf(JsonElement pending, string email) =>
        pending.EnumerateArray().Single(i => i.GetProperty("email").GetString() == email).GetProperty("id").GetGuid();

    private static async Task<HttpResponseMessage> RevokeAsync(HttpClient admin, Guid id) =>
        await admin.PostJsonAsync($"/api/v1/invitations/{id}/revoke", new { }, await admin.SignedInCsrfAsync());

    private static async Task<string> InviteTokenAsync(HttpClient admin, string email, string role = Roles.Member)
    {
        using var invite = await InviteAsync(admin, email, role);
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);
        return TokenFrom((await invite.JsonAsync()).GetProperty("link").GetString()!);
    }

    private static async Task<string> PreviewAnswerAsync(HttpClient browser, string token)
    {
        using var response = await PreviewAsync(browser, token);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            return "200";
        }
        var body = await response.JsonAsync();
        return $"{(int)response.StatusCode} {body.GetProperty("title")} {body.GetProperty("detail")}";
    }

    [Fact]
    public async Task TheListShowsOnlyPendingLinksAndNeverTheirTokens()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        var dev = await InviteTokenAsync(admin, "dev@example.test");
        var ops = await InviteTokenAsync(admin, "ops@example.test", Roles.Auditor);
        var used = await InviteTokenAsync(admin, "used@example.test");
        await InviteTokenAsync(admin, "late@example.test");
        using var browser = app.Browser();
        using (var accepted = await AcceptAsync(browser, used, Password))
        {
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }
        await using (var connection = await app.Db.OpenAsAppAsync())
        await using (var expire = new NpgsqlCommand(
            "UPDATE invitations SET expires_at = now() - interval '1 minute' WHERE email = 'late@example.test'", connection))
        {
            await expire.ExecuteNonQueryAsync(Ct);
        }

        using var response = await admin.GetAsync(Browsing.Url("/api/v1/invitations"), Ct);
        var raw = await response.Content.ReadAsStringAsync(Ct);
        var pending = JsonDocument.Parse(raw).RootElement.EnumerateArray().ToList();

        Assert.Equal(new string?[] { "dev@example.test", "ops@example.test" }, pending.Select(i => i.GetProperty("email").GetString()));
        Assert.Equal(new string?[] { Roles.Member, Roles.Auditor }, pending.Select(i => i.GetProperty("role").GetString()));
        Assert.All(pending, i => Assert.False(i.GetProperty("reset").GetBoolean()));
        Assert.All(pending, i => Assert.Equal("admin@example.test", i.GetProperty("createdByEmail").GetString()));
        Assert.DoesNotContain(dev, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ops, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("token", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARevokedLinkStopsWorkingAndLooksLikeAnyOtherUnusableLink()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        var adminId = (await (await admin.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();
        var token = await InviteTokenAsync(admin, "wrong@example.test", Roles.Admin);
        var id = IdOf(await PendingAsync(admin), "wrong@example.test");
        using var browser = app.Browser();
        Assert.Equal("200", await PreviewAnswerAsync(browser, token));

        using (var revoke = await RevokeAsync(admin, id))
        {
            Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        }

        var answer = await PreviewAnswerAsync(browser, token);
        Assert.StartsWith("404 ", answer, StringComparison.Ordinal);
        Assert.Equal(await PreviewAnswerAsync(browser, InvitationToken.New()), answer);
        using (var accept = await AcceptAsync(browser, token, Password))
        {
            Assert.Equal(HttpStatusCode.NotFound, accept.StatusCode);
        }
        Assert.Empty((await PendingAsync(admin)).EnumerateArray());

        var revoked = (await ChainAsync(app.Db)).Single(e => e.Action == "invitation.revoked");
        Assert.Equal((adminId, id), (revoked.ActorUserId!.Value, revoked.TargetId!.Value));
        var data = JsonDocument.Parse(revoked.Data).RootElement;
        Assert.Equal(InvitationService.RevokedByAdmin, data.GetProperty("reason").GetString());
        Assert.Equal(Roles.Admin, data.GetProperty("role").GetString());
        Assert.DoesNotContain("wrong@example.test", revoked.Data, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OnlyAPendingLinkCanBeRevoked()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        var used = await InviteTokenAsync(admin, "used@example.test");
        await InviteTokenAsync(admin, "twice@example.test");
        var pending = await PendingAsync(admin);
        var (usedId, twiceId) = (IdOf(pending, "used@example.test"), IdOf(pending, "twice@example.test"));
        using var browser = app.Browser();
        using (await AcceptAsync(browser, used, Password))
        {
        }

        using var first = await RevokeAsync(admin, twiceId);
        using var second = await RevokeAsync(admin, twiceId);
        using var afterUse = await RevokeAsync(admin, usedId);
        using var unknown = await RevokeAsync(admin, Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(
            new[] { HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound },
            new[] { second.StatusCode, afterUse.StatusCode, unknown.StatusCode });
        Assert.Single((await ChainAsync(app.Db)).Where(e => e.Action == "invitation.revoked"));
    }

    [Fact]
    public async Task AcceptingOneInvitationRevokesTheOthersForTheSameEmail()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        var first = await InviteTokenAsync(admin, "dev@example.test");
        var second = await InviteTokenAsync(admin, "DEV@example.test", Roles.Auditor);
        await InviteTokenAsync(admin, "other@example.test");
        var secondId = IdOf(await PendingAsync(admin), "DEV@example.test");
        using var browser = app.Browser();

        using (var accepted = await AcceptAsync(browser, first, Password))
        {
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }

        // Before #33 this link stayed usable and could only fail with DuplicateEmail.
        Assert.StartsWith("404 ", await PreviewAnswerAsync(browser, second), StringComparison.Ordinal);
        Assert.Equal(new string?[] { "other@example.test" },
            (await PendingAsync(admin)).EnumerateArray().Select(i => i.GetProperty("email").GetString()));
        var events = await ChainAsync(app.Db);
        var accepted = events.Single(e => e.Action == "invitation.accepted");
        var revoked = events.Single(e => e.Action == "invitation.revoked");
        Assert.Equal((accepted.ActorUserId, secondId), (revoked.ActorUserId, revoked.TargetId!.Value));
        Assert.Equal(InvitationService.AnotherAccepted,
            JsonDocument.Parse(revoked.Data).RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AFailedAcceptLeavesTheOtherInvitationsAlone()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        var first = await InviteTokenAsync(admin, "dev@example.test");
        var second = await InviteTokenAsync(admin, "dev@example.test");
        using var browser = app.Browser();

        using (var weak = await AcceptAsync(browser, first, "short"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        }

        Assert.Equal("200", await PreviewAnswerAsync(browser, second));
        Assert.Equal(2, (await PendingAsync(admin)).GetArrayLength());
        Assert.DoesNotContain(await ChainAsync(app.Db), e => e.Action == "invitation.revoked");
    }

    [Fact]
    public async Task ARevokeAndAnAcceptAtTheSameMomentCannotBothWin()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAdminAsync(app);
        var token = await InviteTokenAsync(admin, "race@example.test");
        var id = IdOf(await PendingAsync(admin), "race@example.test");
        using var browser = app.Browser();
        var csrf = await admin.SignedInCsrfAsync();
        var acceptCsrf = await browser.CsrfAsync();

        var revoking = admin.PostJsonAsync($"/api/v1/invitations/{id}/revoke", new { }, csrf);
        var accepting = browser.PostJsonAsync(
            "/api/v1/invitations/accept", new { token, password = Password, enrolment = (string?)null, code = (string?)null }, acceptCsrf);
        using var revoke = await revoking;
        using var accept = await accepting;

        var revokeWon = revoke.StatusCode == HttpStatusCode.NoContent;
        var acceptWon = accept.StatusCode == HttpStatusCode.Created;
        Assert.True(revokeWon ^ acceptWon, $"revoke {(int)revoke.StatusCode}, accept {(int)accept.StatusCode}");
        await using var context = Context(app.Db);
        Assert.Equal(acceptWon, await context.Users.AnyAsync(u => u.NormalizedEmail == "RACE@EXAMPLE.TEST", Ct));
        var events = await ChainAsync(app.Db);
        Assert.Equal(revokeWon, events.Any(e => e.Action == "invitation.revoked"));
        Assert.Equal(acceptWon, events.Any(e => e.Action == "invitation.accepted"));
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
