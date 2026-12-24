using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Uploads;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Web.Uploads;
using AccessReview.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Systems;

public sealed class SystemEndpointTests(PostgresFixture postgres)
{
    private const string Header = "account_id,login,email,entitlement,privileged,last_login\n";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AuthTestApp> StartAsync() =>
        new(await (await postgres.CreateDatabaseAsync()).MigrateAsync());

    private static async Task<HttpClient> AdminAsync(AuthTestApp app)
    {
        var (_, key) = await app.CreateUserAsync("admin@example.test", Roles.Admin, totp: true);
        var browser = app.Browser();
        await browser.SignInAsync("admin@example.test", key);
        return browser;
    }

    private static async Task<HttpResponseMessage> CreateAsync(HttpClient admin, object body) =>
        await admin.PostJsonAsync("/api/v1/systems", body, await admin.SignedInCsrfAsync());

    private static async Task<HttpResponseMessage> ChangeOwnerAsync(HttpClient admin, Guid system, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, Browsing.Url($"/api/v1/systems/{system}"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("X-XSRF-TOKEN", await admin.SignedInCsrfAsync());
        return await admin.SendAsync(request, Ct);
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient admin, Guid system, string rows)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(Header + rows));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, UploadForm.FileField, "aws.csv");
        using var request = new HttpRequestMessage(HttpMethod.Post, Browsing.Url($"/api/v1/systems/{system}/import")) { Content = form };
        request.Headers.Add("X-XSRF-TOKEN", await admin.SignedInCsrfAsync());
        return await admin.SendAsync(request, Ct);
    }

    [Fact]
    public async Task ACreatedSystemTakesAnUploadThatTheWorkerSyncs()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var created = await CreateAsync(admin, new { name = "AWS IAM", kind = "csv" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var system = (await created.JsonAsync()).GetProperty("id").GetGuid();
        using var accepted = await UploadAsync(admin, system, "A1,alice,,Admin,true,\nA2,bob,,ReadOnly,,\n");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var jobId = (await accepted.JsonAsync()).GetProperty("jobId").GetGuid();

        await using (var worker = new ServiceCollection().AddLogging().AddAccessReviewWorker(app.Db.AppConnectionString).BuildServiceProvider())
        {
            Assert.True(await worker.GetRequiredService<WorkerLoop>().RunOnceAsync(Ct));
        }

        var job = await (await admin.GetAsync(Browsing.Url($"/api/v1/jobs/{jobId}"), Ct)).JsonAsync();
        Assert.Equal(ImportStatus.Applied, job.GetProperty("outcome").GetProperty("status").GetString());
        var systems = await (await admin.GetAsync(Browsing.Url("/api/v1/systems"), Ct)).JsonAsync();
        Assert.NotEqual(JsonValueKind.Null, systems[0].GetProperty("lastSyncAt").ValueKind);
        await using var context = Context(app.Db);
        Assert.Equal(2, await context.Grants.CountAsync(Ct));
    }

    [Fact]
    public async Task CreatingIsAuditedAndADuplicateNameIsAConflict()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var first = await CreateAsync(admin, new { name = "Slack", kind = "csv" });
        using var second = await CreateAsync(admin, new { name = "Slack", kind = "csv" });

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Conflict), (first.StatusCode, second.StatusCode));
        Assert.Equal("system.created", Assert.Single(await ChainAsync(app.Db)).Action);
    }

    [Fact]
    public async Task ASecondSystemForOneInstallationIsAConflict()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var first = await CreateAsync(admin, new { name = "GitHub org", kind = "github", installationId = 42 });
        using var second = await CreateAsync(admin, new { name = "GitHub org again", kind = "github", installationId = 42 });

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Conflict), (first.StatusCode, second.StatusCode));
        Assert.Equal("That GitHub installation already has a system", (await second.JsonAsync()).GetProperty("title").GetString());
    }

    // Both can pass the endpoint's own check at once (#83); the unique index lets only one in.
    [Fact]
    public async Task TwoAdminsCreatingOneInstallationAtOnceGetOneSystem()
    {
        await using var app = await StartAsync();
        using var one = await AdminAsync(app);
        var (_, key) = await app.CreateUserAsync("admin2@example.test", Roles.Admin, totp: true);
        using var two = app.Browser();
        await two.SignInAsync("admin2@example.test", key);

        var responses = await Task.WhenAll(
            CreateAsync(one, new { name = "GitHub org", kind = "github", installationId = 42 }),
            CreateAsync(two, new { name = "GitHub org too", kind = "github", installationId = 42 }));

        try
        {
            var codes = responses.Select(r => r.StatusCode).Order().ToArray();
            Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Conflict), (codes[0], codes[1]));
            var conflict = responses.Single(r => r.StatusCode == HttpStatusCode.Conflict);
            Assert.Equal("That GitHub installation already has a system", (await conflict.JsonAsync()).GetProperty("title").GetString());
            await using var context = Context(app.Db);
            Assert.Equal(1, await context.Systems.CountAsync(Ct));
            Assert.Equal("system.created", Assert.Single(await ChainAsync(app.Db)).Action);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("", "csv")]
    [InlineData("GitHub", "github")]
    [InlineData("Slack", "CSV")]
    public async Task BadSystemsAre400(string name, string kind)
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var response = await CreateAsync(admin, new { name, kind });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AnOwnerMustBeAnActiveUserWhoIsntAnAuditor()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (disabled, _) = await app.CreateUserAsync("gone@example.test");
        await app.WithUserAsync(disabled.Id, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });
        var (auditor, _) = await app.CreateUserAsync("auditor@example.test", Roles.Auditor);

        using var unknown = await CreateAsync(admin, new { name = "A", kind = "csv", ownerUserId = Guid.CreateVersion7() });
        using var gone = await CreateAsync(admin, new { name = "B", kind = "csv", ownerUserId = disabled.Id });
        // Owners mark remediations done and review as a fallback; Auditors change nothing.
        using var audits = await CreateAsync(admin, new { name = "C", kind = "csv", ownerUserId = auditor.Id });

        Assert.Equal(
            (HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest),
            (unknown.StatusCode, gone.StatusCode, audits.StatusCode));
    }

    [Fact]
    public async Task UploadingToAGithubSystemIsAConflict()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var github = Guid.CreateVersion7();
        await using (var conn = await app.Db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(conn, "INSERT INTO systems (id, name, kind) VALUES ($1, 'GitHub', 'github')", github);
        }

        using var response = await UploadAsync(admin, github, "A1,alice,,Admin,,\n");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task ChangingAndClearingTheOwnerAreAuditedWithFromAndTo()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (first, _) = await app.CreateUserAsync("first@example.test");
        var (second, _) = await app.CreateUserAsync("second@example.test");
        using var created = await CreateAsync(admin, new { name = "AWS", kind = "csv", ownerUserId = first.Id });
        var system = (await created.JsonAsync()).GetProperty("id").GetGuid();

        using var changed = await ChangeOwnerAsync(admin, system, new { ownerUserId = second.Id });
        using var cleared = await ChangeOwnerAsync(admin, system, new { ownerUserId = (Guid?)null });
        using var again = await ChangeOwnerAsync(admin, system, new { ownerUserId = (Guid?)null });

        Assert.Equal(second.Id, (await changed.JsonAsync()).GetProperty("ownerUserId").GetGuid());
        Assert.Equal(JsonValueKind.Null, (await cleared.JsonAsync()).GetProperty("ownerUserId").ValueKind);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var events = (await ChainAsync(app.Db)).Where(e => e.Action == "system.owner_changed").ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(system, e.TargetId));
        var (to, off) = (JsonDocument.Parse(events[0].Data).RootElement, JsonDocument.Parse(events[1].Data).RootElement);
        Assert.Equal((first.Id, second.Id), (to.GetProperty("from").GetGuid(), to.GetProperty("to").GetGuid()));
        Assert.Equal((second.Id, JsonValueKind.Null), (off.GetProperty("from").GetGuid(), off.GetProperty("to").ValueKind));
    }

    [Fact]
    public async Task ABadOwnerChangeIsRefusedAndChangesNothing()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var (owner, _) = await app.CreateUserAsync("owner@example.test");
        var (disabled, _) = await app.CreateUserAsync("gone@example.test");
        await app.WithUserAsync(disabled.Id, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });
        var (auditor, _) = await app.CreateUserAsync("auditor@example.test", Roles.Auditor);
        using var created = await CreateAsync(admin, new { name = "AWS", kind = "csv", ownerUserId = owner.Id });
        var system = (await created.JsonAsync()).GetProperty("id").GetGuid();

        object[] refused =
        [
            new { },
            new { ownerUserId = "not-a-guid" },
            new { ownerUserId = 7 },
            new { ownerUserId = Guid.CreateVersion7() },
            new { ownerUserId = disabled.Id },
            new { ownerUserId = auditor.Id },
        ];
        foreach (var body in refused)
        {
            using var response = await ChangeOwnerAsync(admin, system, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var unknown = await ChangeOwnerAsync(admin, Guid.CreateVersion7(), new { ownerUserId = owner.Id });

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        await using var context = Context(app.Db);
        Assert.Equal(owner.Id, (await context.Systems.SingleAsync(Ct)).OwnerUserId);
        Assert.DoesNotContain(await ChainAsync(app.Db), e => e.Action == "system.owner_changed");
    }
}
