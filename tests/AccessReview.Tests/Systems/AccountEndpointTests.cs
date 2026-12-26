using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AccessReview.Core;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Csv;
using AccessReview.Core.Database;
using AccessReview.Core.People;
using AccessReview.Core.Systems;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Systems;

public sealed class AccountEndpointTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Two people; accounts A1 (alice's email, links itself) and A2 (no email, unlinked).</summary>
    private async Task<AuthTestApp> StartAsync()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        var system = Guid.CreateVersion7();
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind) VALUES ($1, 'Slack', 'csv')", system);
        }
        await using var context = Context(db);
        var audit = new AuditLog(context, TimeProvider.System);
        using (var people = new MemoryStream(Encoding.UTF8.GetBytes(
            "employee_id,email,name,department,manager_employee_id,status,end_date\nE1,alice@x.test,Alice,,,active,\nE2,bob@x.test,Bob,,,active,\n")))
        {
            await new PeopleImport(context, audit, new OrgCalendar(TimeZoneInfo.Utc, TimeProvider.System))
                .ApplyAsync(PeopleFile.Parse(CsvReader.Read(people, PeopleFile.Columns)), true, null, null, Ct);
        }
        using (var grants = new MemoryStream(Encoding.UTF8.GetBytes(
            "account_id,login,email,entitlement,privileged,last_login\nA1,alice,alice@x.test,member,,\nA2,bot,,member,,\n")))
        {
            await new SystemImport(context, audit, TimeProvider.System)
                .ApplyAsync(system, SystemFile.Parse(CsvReader.Read(grants, SystemFile.Columns)), new string('a', 64), true, null, Ct);
        }
        return new AuthTestApp(db);
    }

    private static async Task<HttpClient> AdminAsync(AuthTestApp app)
    {
        var (_, key) = await app.CreateUserAsync("admin@example.test", Roles.Admin, totp: true);
        var browser = app.Browser();
        await browser.SignInAsync("admin@example.test", key);
        return browser;
    }

    private static async Task<Guid> IdAsync<T>(AuthTestApp app, Func<AppDbContext, IQueryable<T>> query, Func<T, Guid> id)
    {
        await using var context = Context(app.Db);
        return id(await query(context).SingleAsync(Ct));
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient admin, Guid account, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Browsing.Url($"/api/v1/accounts/{account}/person"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("X-XSRF-TOKEN", await admin.SignedInCsrfAsync());
        return await admin.SendAsync(request, Ct);
    }

    [Fact]
    public async Task TheUnlinkedListHasOnlyUnlinkedAccounts()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        var page = await (await admin.GetAsync(Browsing.Url("/api/v1/accounts?unlinked=true"), Ct)).JsonAsync();

        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal("bot", page.GetProperty("items")[0].GetProperty("login").GetString());
    }

    [Fact]
    public async Task AManualLinkIsSetAndAudited()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var bot = await IdAsync(app, c => c.Accounts.Where(a => a.Login == "bot"), a => a.Id);
        var bob = await IdAsync(app, c => c.People.Where(p => p.EmployeeId == "E2"), p => p.Id);

        using var response = await PutAsync(admin, bot, new { personId = bob });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal((bob, AccountLinker.Manual), (body.GetProperty("personId").GetGuid(), body.GetProperty("linkSource").GetString()));
        var e = (await ChainAsync(app.Db)).Last();
        Assert.Equal(("account.linked", bot), (e.Action, e.TargetId!.Value));
    }

    [Fact]
    public async Task NoPersonIsAManualDecisionAndAutomaticHandsItBack()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var alice = await IdAsync(app, c => c.Accounts.Where(a => a.Login == "alice"), a => a.Id);

        using var none = await PutAsync(admin, alice, new { personId = (Guid?)null });
        var noneBody = await none.JsonAsync();
        using var auto = await PutAsync(admin, alice, new { automatic = true });
        var autoBody = await auto.JsonAsync();

        Assert.Equal(AccountLinker.Manual, noneBody.GetProperty("linkSource").GetString());
        Assert.Equal(JsonValueKind.Null, noneBody.GetProperty("personId").ValueKind);
        Assert.Equal(AccountLinker.Email, autoBody.GetProperty("linkSource").GetString());
    }

    [Fact]
    public async Task UndecidedAccountsComeWithASuggestionUntilSomeoneDecides()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        await using (var db = await app.Db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(db, "UPDATE accounts SET login = 'bob' WHERE login = 'bot'");
        }
        var account = await IdAsync(app, c => c.Accounts.Where(a => a.Login == "bob"), a => a.Id);
        const string Undecided = "/api/v1/accounts?undecided=true";

        var page = await (await admin.GetAsync(Browsing.Url(Undecided), Ct)).JsonAsync();

        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(("E2", JsonValueKind.Null), (
            item.GetProperty("suggestion").GetProperty("employeeId").GetString(), item.GetProperty("person").ValueKind));

        // Deciding "no person" takes it off the list, though it still has none.
        using var none = await PutAsync(admin, account, new { personId = (Guid?)null });
        Assert.Equal(HttpStatusCode.OK, none.StatusCode);
        var after = await (await admin.GetAsync(Browsing.Url(Undecided), Ct)).JsonAsync();
        var unlinked = await (await admin.GetAsync(Browsing.Url("/api/v1/accounts?unlinked=true"), Ct)).JsonAsync();
        Assert.Equal((0, 1), (after.GetProperty("total").GetInt32(), unlinked.GetProperty("total").GetInt32()));
        Assert.Equal(JsonValueKind.Null, unlinked.GetProperty("items")[0].GetProperty("suggestion").ValueKind);
    }

    [Fact]
    public async Task AnEmployeeIdLinksAndABadOneChangesNothing()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var bot = await IdAsync(app, c => c.Accounts.Where(a => a.Login == "bot"), a => a.Id);

        using var unknown = await PutAsync(admin, bot, new { employeeId = "E999" });
        using var blank = await PutAsync(admin, bot, new { employeeId = " " });
        using var both = await PutAsync(admin, bot, new { employeeId = "E2", automatic = true });
        Assert.All([unknown, blank, both], r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.DoesNotContain(await ChainAsync(app.Db), e => e.TargetId == bot);

        using var linked = await PutAsync(admin, bot, new { employeeId = " E2 " });

        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        var body = await linked.JsonAsync();
        Assert.Equal(("Bob", AccountLinker.Manual), (
            body.GetProperty("person").GetProperty("name").GetString(), body.GetProperty("linkSource").GetString()));
    }

    [Fact]
    public async Task AnUnknownPersonIs400AndAnUnknownAccount404()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var bot = await IdAsync(app, c => c.Accounts.Where(a => a.Login == "bot"), a => a.Id);

        using var badPerson = await PutAsync(admin, bot, new { personId = Guid.CreateVersion7() });
        using var badAccount = await PutAsync(admin, Guid.CreateVersion7(), new { personId = (Guid?)null });

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.NotFound), (badPerson.StatusCode, badAccount.StatusCode));
    }
}
