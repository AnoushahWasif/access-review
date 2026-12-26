using System.Net;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Tests.Database;
using AccessReview.Web.Accounts;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Auth;

/// <summary>
/// #222: recovery codes are shown once after enrolling an app, can be replaced, and are audited without the codes.
/// Sign-in endpoints allow 10 requests a minute, so each test stays under.
/// </summary>
public sealed class RecoveryCodeTests(PostgresFixture postgres)
{
    private const string Email = "lead@example.test";
    private const string Password = AuthTestApp.Password;
    private const string Endpoint = "/api/v1/auth/recovery-codes";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AuthTestApp> StartAsync() => new(await (await postgres.CreateDatabaseAsync()).MigrateAsync());

    private static async Task<List<string>> GiveCodesAsync(AuthTestApp app, Guid id)
    {
        var codes = new List<string>();
        await app.WithUserAsync(id, async (users, u) =>
            codes.AddRange((await users.GenerateNewTwoFactorRecoveryCodesAsync(u, RecoveryCodes.Count))!));
        return codes;
    }

    private static List<string> CodesIn(JsonElement body) =>
        [.. body.GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!)];

    private static async Task<HttpResponseMessage> RecoverAsync(HttpClient browser, string recoveryCode) =>
        await browser.PostJsonAsync("/api/v1/auth/totp", new { recoveryCode }, await browser.CsrfAsync());

    private static async Task<HttpResponseMessage> MakeNewAsync(HttpClient browser, string? code) =>
        await browser.PostJsonAsync(Endpoint, new { code }, await browser.SignedInCsrfAsync());

    // The step after the one that signed in: each step's code works once (#31).
    private static string NextCode(string key) => Totp.Code(key, DateTimeOffset.UtcNow.AddSeconds(30));

    private static async Task<int> LeftAsync(HttpClient browser)
    {
        using var response = await browser.GetAsync(Browsing.Url(Endpoint), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("left").GetInt32();
    }

    [Fact]
    public async Task EnrollingFromTheSetupLinkGivesTenCodesAndOneSignsIn()
    {
        await using var app = await StartAsync();
        using var output = new StringWriter();
        Assert.Equal(BootstrapAdminCommand.Ok,
            await BootstrapAdminCommand.RunAsync(app.Services, ["bootstrap-admin", "--email", Email], output, Ct));
        var text = output.ToString();
        var token = text[(text.IndexOf("#token=", StringComparison.Ordinal) + "#token=".Length)..].Split('\n', '\r')[0].Trim();
        using var browser = app.Browser();
        using var preview = await browser.PostJsonAsync("/api/v1/invitations/preview", new { token }, await browser.CsrfAsync());
        var setup = await preview.JsonAsync();

        using var accepted = await browser.PostJsonAsync("/api/v1/invitations/accept", new
        {
            token,
            password = Password,
            enrolment = setup.GetProperty("enrolment").GetString(),
            code = Totp.Code(setup.GetProperty("totpSecret").GetString()!, DateTimeOffset.UtcNow),
        }, await browser.CsrfAsync());

        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var codes = CodesIn(await accepted.JsonAsync());
        Assert.Equal(RecoveryCodes.Count, codes.Distinct().Count());
        Assert.All(codes, c => Assert.Equal(c, RecoveryCodes.Normalize(c)));
        using (await browser.LoginAsync(Email, Password))
        {
        }
        using (var used = await RecoverAsync(browser, codes[3]))
        {
            Assert.Equal(HttpStatusCode.OK, used.StatusCode);
        }
        Assert.Equal(9, await LeftAsync(browser));

        var events = await ChainAsync(app.Db);
        string[] actions = ["invitation.created", "invitation.accepted", "user.recovery_codes_made", "user.recovery_code_used"];
        Assert.Equal(actions, events.Select(e => e.Action));
        Assert.Equal("""{"left": 9}""", events[^1].Data);
        Assert.All(events, e => Assert.DoesNotContain(codes, c => e.Data.Contains(c, StringComparison.Ordinal)));
        Assert.True(AuditChain.Verify(events).Valid);
    }

    [Fact]
    public async Task ACodeWorksHoweverItIsTyped()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email, totp: true);
        var codes = await GiveCodesAsync(app, user.Id);
        using var browser = app.Browser();
        using (await browser.LoginAsync(Email, Password))
        {
        }

        using var used = await RecoverAsync(browser, $" {codes[0].Replace("-", "", StringComparison.Ordinal).ToLowerInvariant()} ");

        Assert.Equal(HttpStatusCode.OK, used.StatusCode);
    }

    [Fact]
    public async Task AWrongCodeUsesNothingUpAndIsNotAudited()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email, totp: true);
        await GiveCodesAsync(app, user.Id);
        using var browser = app.Browser();
        using (await browser.LoginAsync(Email, Password))
        {
        }

        using var wrong = await RecoverAsync(browser, "AAAAA-AAAAA");

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        await app.WithUserAsync(user.Id, async (users, u) =>
            Assert.Equal(RecoveryCodes.Count, await users.CountRecoveryCodesAsync(u)));
        Assert.Empty(await ChainAsync(app.Db));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("locked")]
    public async Task ACodeDoesNotSignInSomeoneStoppedAfterThePasswordStep(string how)
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email, totp: true);
        var codes = await GiveCodesAsync(app, user.Id);
        using var browser = app.Browser();
        using (await browser.LoginAsync(Email, Password))
        {
        }
        await app.WithUserAsync(user.Id, async (users, u) =>
        {
            if (how == "disabled")
            {
                u.DisabledAt = DateTimeOffset.UtcNow;
                await users.UpdateAsync(u);
            }
            else
            {
                await users.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddMinutes(15));
            }
        });

        using var refused = await RecoverAsync(browser, codes[0]);

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        await app.WithUserAsync(user.Id, async (users, u) =>
            Assert.Equal(RecoveryCodes.Count, await users.CountRecoveryCodesAsync(u)));
    }

    [Fact]
    public async Task OneCodeUsedTwiceAtTheSameMomentSignsInOnce()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email, totp: true);
        var codes = await GiveCodesAsync(app, user.Id);
        using var first = app.Browser();
        using var second = app.Browser();
        using (await first.LoginAsync(Email, Password))
        using (await second.LoginAsync(Email, Password))
        {
        }

        var answers = await Task.WhenAll(RecoverAsync(first, codes[0]), RecoverAsync(second, codes[0]));

        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Unauthorized);
        Assert.Single(await ChainAsync(app.Db));
        foreach (var answer in answers)
        {
            answer.Dispose();
        }
    }

    [Fact]
    public async Task NewCodesReplaceTheOldOnes()
    {
        await using var app = await StartAsync();
        var (user, key) = await app.CreateUserAsync(Email, totp: true);
        var old = await GiveCodesAsync(app, user.Id);
        using var browser = app.Browser();
        await browser.SignInAsync(Email, key);

        using var made = await MakeNewAsync(browser, NextCode(key!));

        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var codes = CodesIn(await made.JsonAsync());
        Assert.Equal(RecoveryCodes.Count, codes.Count);
        Assert.Equal(RecoveryCodes.Count, await LeftAsync(browser));
        await app.WithUserAsync(user.Id, async (users, u) =>
        {
            Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(u, old[0])).Succeeded);
            Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[0])).Succeeded);
        });
        var audited = Assert.Single(await ChainAsync(app.Db));
        Assert.Equal(("user.recovery_codes_made", """{"count": 10}"""), (audited.Action, audited.Data));
        Assert.Equal((user.Id, user.Id), (audited.ActorUserId!.Value, audited.TargetId!.Value));
    }

    [Fact]
    public async Task NewCodesNeedAFreshAuthenticatorCodeAndWrongOnesCount()
    {
        await using var app = await StartAsync();
        var (user, key) = await app.CreateUserAsync(Email, totp: true);
        var old = await GiveCodesAsync(app, user.Id);
        using var browser = app.Browser();
        await browser.SignInAsync(Email, key);

        // A recovery code isn't an authenticator code: it can't be traded for ten more.
        foreach (var wrong in new[] { null, "", "not-a-code", old[0] })
        {
            using var refused = await MakeNewAsync(browser, wrong);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        await app.WithUserAsync(user.Id, async (users, u) =>
        {
            Assert.Equal(2, u.AccessFailedCount);
            Assert.Equal(RecoveryCodes.Count, await users.CountRecoveryCodesAsync(u));
            await users.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddMinutes(15));
        });
        using var locked = await MakeNewAsync(browser, NextCode(key!));
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Empty(await ChainAsync(app.Db));
    }

    [Fact]
    public async Task WithoutAnAuthenticatorThereAreNoCodes()
    {
        await using var app = await StartAsync();
        await app.CreateUserAsync(Email);
        using var browser = app.Browser();
        await browser.SignInAsync(Email);

        Assert.Equal(0, await LeftAsync(browser));
        using var refused = await MakeNewAsync(browser, "123456");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Theory]
    [InlineData("ABCDE-FGHJK", "ABCDE-FGHJK")]
    [InlineData(" abcde fghjk ", "ABCDE-FGHJK")]
    [InlineData("abcde–fghjk", "ABCDE-FGHJK")]
    [InlineData("abc", "ABC")]
    [InlineData("---", "")]
    public void TypedCodesAreReadAsIssued(string typed, string expected) =>
        Assert.Equal(expected, RecoveryCodes.Normalize(typed));
}
