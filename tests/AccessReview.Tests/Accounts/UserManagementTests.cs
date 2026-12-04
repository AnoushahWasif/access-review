using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Accounts;

public sealed class UserManagementTests(PostgresFixture postgres)
{
    private const string AdminEmail = "admin@example.test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AuthTestApp> StartAsync(bool checkStampEveryRequest = true) =>
        new(await (await postgres.CreateDatabaseAsync()).MigrateAsync(), services =>
        {
            if (checkStampEveryRequest)
            {
                services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);
            }
        });

    private static async Task<HttpClient> AdminAsync(AuthTestApp app, string email = AdminEmail)
    {
        var (_, key) = await app.CreateUserAsync(email, Roles.Admin, totp: true);
        var browser = app.Browser();
        await browser.SignInAsync(email, key);
        return browser;
    }

    private static async Task<HttpResponseMessage> PatchAsync(HttpClient browser, Guid id, object body, string? csrf = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, Browsing.Url($"/api/v1/users/{id}"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("X-XSRF-TOKEN", csrf ?? await browser.SignedInCsrfAsync());
        return await browser.SendAsync(request, Ct);
    }

    private static async Task<AppUser> ReloadAsync(AuthTestApp app, Guid id)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>().FindByIdAsync(id.ToString()))!;
    }

    [Fact]
    public async Task TheListShowsEveryUserAndNoSecrets()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        await app.CreateUserAsync("b.member@example.test");
        await app.CreateUserAsync("a.auditor@example.test", Roles.Auditor);

        using var response = await admin.GetAsync(Browsing.Url("/api/v1/users"), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        var list = (await response.JsonAsync()).EnumerateArray().ToList();

        string[] sortedByEmail = ["a.auditor@example.test", "admin@example.test", "b.member@example.test"];
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(sortedByEmail, list.Select(u => u.GetProperty("email").GetString()!).ToArray());
        Assert.Equal("auditor", list[0].GetProperty("role").GetString());
        Assert.True(list[1].GetProperty("totpEnabled").GetBoolean());
        foreach (var secret in new[] { "passwordHash", "securityStamp", "concurrencyStamp", "AQAAAA" })
        {
            Assert.DoesNotContain(secret, body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ARoleChangeEndsTheirSessionAndAppliesAtNextSignIn()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync("member@example.test");
        using var memberBrowser = app.Browser();
        await memberBrowser.SignInAsync("member@example.test");

        using var changed = await PatchAsync(admin, member.Id, new { role = "auditor" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("auditor", (await changed.JsonAsync()).GetProperty("role").GetString());

        using (var stale = await memberBrowser.MeAsync())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        }
        await memberBrowser.SignInAsync("member@example.test");
        using var me = await memberBrowser.MeAsync();
        Assert.Equal("auditor", (await me.JsonAsync()).GetProperty("role").GetString());
    }

    [Fact]
    public async Task DisablingBlocksSignInAndReEnablingAllowsItAgain()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync("member@example.test");

        using (var disabled = await PatchAsync(admin, member.Id, new { disabled = true }))
        {
            Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
            Assert.NotEqual(JsonValueKind.Null, (await disabled.JsonAsync()).GetProperty("disabledAt").ValueKind);
        }
        using (var blocked = app.Browser())
        using (var login = await blocked.LoginAsync("member@example.test", AuthTestApp.Password))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }

        using (var enabled = await PatchAsync(admin, member.Id, new { disabled = false }))
        {
            Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        }
        using var back = app.Browser();
        await back.SignInAsync("member@example.test");
    }

    [Theory]
    [InlineData("""{ "role": "member" }""")]
    [InlineData("""{ "disabled": true }""")]
    [InlineData("""{ "role": "admin" }""")]
    public async Task AnAdminCannotChangeThemselves(string json)
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var me = (await (await admin.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();

        using var response = await PatchAsync(admin, me, JsonDocument.Parse(json).RootElement);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var after = await ReloadAsync(app, me);
        Assert.Equal(Roles.Admin, after.Role);
        Assert.Null(after.DisabledAt);
    }

    [Fact]
    public async Task PromotingSomeoneWithoutTotpToAdminIsRefused()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (noTotp, _) = await app.CreateUserAsync("no-totp@example.test");
        var (withTotp, _) = await app.CreateUserAsync("with-totp@example.test", totp: true);

        using (var refused = await PatchAsync(admin, noTotp.Id, new { role = "admin" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        }
        Assert.Equal(Roles.Member, (await ReloadAsync(app, noTotp.Id)).Role);

        using var promoted = await PatchAsync(admin, withTotp.Id, new { role = "admin" });
        Assert.Equal(HttpStatusCode.OK, promoted.StatusCode);
    }

    [Theory]
    [InlineData("""{ }""")]
    [InlineData("""{ "role": "owner" }""")]
    [InlineData("""{ "role": "Admin" }""")]
    [InlineData("""{ "role": "" }""")]
    public async Task BadChangesAreRefusedBeforeAnythingIsRead(string json)
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync("member@example.test");

        using var response = await PatchAsync(admin, member.Id, JsonDocument.Parse(json).RootElement);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(Roles.Member, (await ReloadAsync(app, member.Id)).Role);
    }

    [Fact]
    public async Task AnUnknownUserIs404()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var response = await PatchAsync(admin, Guid.CreateVersion7(), new { disabled = true });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ANoOpChangeKeepsTheirSession()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (member, _) = await app.CreateUserAsync("member@example.test");
        using var memberBrowser = app.Browser();
        await memberBrowser.SignInAsync("member@example.test");

        using var response = await PatchAsync(admin, member.Id, new { role = "member", disabled = false });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var me = await memberBrowser.MeAsync();
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    /// <summary>
    /// SR7: an admin disabled a moment ago still holds a session that passes the 1-minute stamp
    /// check. Their changes must still be refused, because the endpoint asks the database.
    /// </summary>
    [Fact]
    public async Task ADisabledAdminsStillValidSessionCannotChangeAnyone()
    {
        await using var app = await StartAsync(checkStampEveryRequest: false);
        using var first = await AdminAsync(app, "first@example.test");
        using var second = await AdminAsync(app, "second@example.test");
        var (member, _) = await app.CreateUserAsync("member@example.test");
        var firstId = (await (await first.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();

        using (var disable = await PatchAsync(second, firstId, new { disabled = true }))
        {
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        }
        using var attempt = await PatchAsync(first, member.Id, new { role = "auditor" });

        Assert.Equal(HttpStatusCode.Forbidden, attempt.StatusCode);
        Assert.Equal(Roles.Member, (await ReloadAsync(app, member.Id)).Role);
    }

    /// <summary>SR7, threat E2: the race that would leave nobody able to administer the install.</summary>
    [Fact]
    public async Task TwoAdminsDisablingEachOtherAtOnceLeaveOneActiveAdmin()
    {
        await using var app = await StartAsync(checkStampEveryRequest: false);
        using var first = await AdminAsync(app, "first@example.test");
        using var second = await AdminAsync(app, "second@example.test");
        var firstId = (await (await first.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();
        var secondId = (await (await second.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();

        // Tokens first, so the two PATCHes go out together rather than each behind its own GET.
        var firstCsrf = await first.SignedInCsrfAsync();
        var secondCsrf = await second.SignedInCsrfAsync();
        var responses = await Task.WhenAll(
            PatchAsync(first, secondId, new { disabled = true }, firstCsrf),
            PatchAsync(second, firstId, new { disabled = true }, secondCsrf));

        var statuses = responses.Select(r => r.StatusCode).Order().ToList();
        foreach (var response in responses)
        {
            response.Dispose();
        }
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Forbidden }, statuses);
        var stillActive = new[] { await ReloadAsync(app, firstId), await ReloadAsync(app, secondId) }
            .Count(u => u.DisabledAt is null);
        Assert.Equal(1, stillActive);
    }

    [Fact]
    public async Task ARoleChangeAndADisableAreBothAuditedWithTheActor()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var adminId = (await (await admin.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();
        var (member, _) = await app.CreateUserAsync("member@example.test");

        using (var response = await PatchAsync(admin, member.Id, new { role = "auditor", disabled = true }))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var events = await ChainAsync(app.Db);
        string[] actions = ["user.role_changed", "user.disabled"];
        Assert.Equal(actions, events.Select(e => e.Action));
        Assert.All(events, e => Assert.Equal((adminId, member.Id), (e.ActorUserId!.Value, e.TargetId!.Value)));
        var data = JsonDocument.Parse(events[0].Data).RootElement;
        Assert.Equal(("member", "auditor"), (data.GetProperty("from").GetString(), data.GetProperty("to").GetString()));
        Assert.True(AuditChain.Verify(events).Valid);
    }

    [Fact]
    public async Task RefusedAndNoOpChangesWriteNothing()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var adminId = (await (await admin.MeAsync()).JsonAsync()).GetProperty("id").GetGuid();
        var (member, _) = await app.CreateUserAsync("member@example.test");

        (Guid Id, object Body)[] refused =
        [
            (adminId, new { role = "member" }),
            (member.Id, new { role = "admin" }),
            (member.Id, new { role = "owner" }),
            (member.Id, new { role = "member", disabled = false }),
        ];
        foreach (var (id, body) in refused)
        {
            using var response = await PatchAsync(admin, id, body);
        }

        Assert.Empty(await ChainAsync(app.Db));
    }
}
