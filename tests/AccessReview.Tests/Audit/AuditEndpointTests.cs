using System.Net;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Audit;

public sealed class AuditEndpointTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AuthTestApp> StartAsync(int events)
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        for (var i = 1; i <= events; i++)
        {
            await WriteCommittedAsync(db, "user.disabled", new { i });
        }
        var app = new AuthTestApp(db);
        await app.CreateUserAsync("auditor@example.test", Roles.Auditor);
        return app;
    }

    private static async Task<HttpClient> AuditorAsync(AuthTestApp app)
    {
        var auditor = app.Browser();
        await auditor.SignInAsync("auditor@example.test");
        return auditor;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(HttpClient browser, string path)
    {
        using var response = await browser.GetAsync(Browsing.Url(path), Ct);
        return (response.StatusCode, await response.JsonAsync());
    }

    [Fact]
    public async Task PagesRunNewestFirstAndCarryTheDataAsAnObject()
    {
        await using var app = await StartAsync(events: 5);
        using var auditor = await AuditorAsync(app);

        var (status, first) = await GetAsync(auditor, "/api/v1/audit-events?limit=2");
        var lastSeq = first[1].GetProperty("seq").GetInt64();
        var (_, second) = await GetAsync(auditor, $"/api/v1/audit-events?limit=2&before={lastSeq}");

        int[] newest = [5, 4], next = [3, 2];
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(newest, first.EnumerateArray().Select(e => e.GetProperty("data").GetProperty("i").GetInt32()));
        Assert.Equal(next, second.EnumerateArray().Select(e => e.GetProperty("data").GetProperty("i").GetInt32()));
        Assert.Matches("^[0-9a-f]{64}$", first[0].GetProperty("hash").GetString());
    }

    [Fact]
    public async Task FilteringByTargetReturnsOnlyThatTarget()
    {
        await using var app = await StartAsync(events: 3);
        using var auditor = await AuditorAsync(app);
        var target = (await ChainAsync(app.Db))[1].TargetId;

        var (_, body) = await GetAsync(auditor, $"/api/v1/audit-events?targetType=user&targetId={target}");

        Assert.Equal(target, Assert.Single(body.EnumerateArray()).GetProperty("targetId").GetGuid());
    }

    [Fact]
    public async Task EventsNameTheActorAndAUserTargetByEmail()
    {
        await using var app = await StartAsync(events: 1);
        var (admin, _) = await app.CreateUserAsync("admin@example.test", Roles.Admin, totp: true);
        var (member, _) = await app.CreateUserAsync("member@example.test");
        await using (var context = Context(app.Db))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            var audit = new AuditLog(context, TimeProvider.System);
            await audit.WriteAsync(admin.Id, "user.role_changed", "user", member.Id, new { From = "member", To = "auditor" }, Ct);
            // A system that happens to share an id with a user isn't that user.
            await audit.WriteAsync(admin.Id, "system.created", "system", member.Id, null, Ct);
            await transaction.CommitAsync(Ct);
        }
        using var auditor = await AuditorAsync(app);

        var (_, body) = await GetAsync(auditor, "/api/v1/audit-events");

        var (system, role, nobody) = (body[0], body[1], body[2]);
        Assert.Equal(("admin@example.test", JsonValueKind.Null),
            (system.GetProperty("actorEmail").GetString(), system.GetProperty("targetEmail").ValueKind));
        Assert.Equal(("admin@example.test", "member@example.test"),
            (role.GetProperty("actorEmail").GetString(), role.GetProperty("targetEmail").GetString()));
        // The seeded event: no actor, and a target id that is no user's.
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null),
            (nobody.GetProperty("actorEmail").ValueKind, nobody.GetProperty("targetEmail").ValueKind));
    }

    [Fact]
    public async Task UserIdsInAnEventsDataAreNamedOnlyWhereTheActionHoldsThem()
    {
        await using var app = await StartAsync(events: 0);
        var (admin, _) = await app.CreateUserAsync("admin@example.test", Roles.Admin, totp: true);
        var (member, _) = await app.CreateUserAsync("member@example.test");
        await using (var context = Context(app.Db))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            var audit = new AuditLog(context, TimeProvider.System);
            await audit.WriteAsync(admin.Id, "system.owner_changed", "system", Guid.CreateVersion7(),
                new { From = admin.Id, To = member.Id }, Ct);
            await audit.WriteAsync(admin.Id, "campaign_item.reassigned", "campaign_item", Guid.CreateVersion7(),
                new { From = (Guid?)null, To = Guid.CreateVersion7(), Reason = "Left" }, Ct);
            // Not one of the listed actions, so a user id in its data stays an id.
            await audit.WriteAsync(admin.Id, "people.imported", "upload", Guid.CreateVersion7(), new { From = member.Id }, Ct);
            await transaction.CommitAsync(Ct);
        }
        using var auditor = await AuditorAsync(app);

        var (_, body) = await GetAsync(auditor, "/api/v1/audit-events");

        var (other, reassigned, owner) = (body[0].GetProperty("dataEmails"), body[1].GetProperty("dataEmails"), body[2].GetProperty("dataEmails"));
        Assert.Equal(("admin@example.test", "member@example.test"), (owner.GetProperty("from").GetString(), owner.GetProperty("to").GetString()));
        // No reviewer before, and one that isn't a user: nothing to name.
        Assert.Empty(reassigned.EnumerateObject());
        Assert.Empty(other.EnumerateObject());
        Assert.Equal(member.Id, body[0].GetProperty("data").GetProperty("from").GetGuid());
    }

    [Fact]
    public async Task AnInvitationIsNamedByTheInvitedEmailThoughTheLogDoesntHoldIt()
    {
        await using var app = await StartAsync(events: 0);
        var (_, key) = await app.CreateUserAsync("admin@example.test", Roles.Admin, totp: true);
        using var admin = app.Browser();
        await admin.SignInAsync("admin@example.test", key);
        using (var invite = await admin.PostJsonAsync("/api/v1/invitations",
                   new { email = "new.hire@example.test", role = Roles.Member }, await admin.SignedInCsrfAsync()))
        {
            Assert.Equal(HttpStatusCode.Created, invite.StatusCode);
        }
        using var auditor = await AuditorAsync(app);

        var (_, body) = await GetAsync(auditor, "/api/v1/audit-events?targetType=invitation");

        var created = Assert.Single(body.EnumerateArray());
        Assert.Equal("new.hire@example.test", created.GetProperty("targetEmail").GetString());
        Assert.DoesNotContain("new.hire", created.GetProperty("data").GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=201")]
    [InlineData("before=0")]
    [InlineData("before=-5")]
    public async Task OutOfRangePagingIs400(string query)
    {
        await using var app = await StartAsync(events: 1);
        using var auditor = await AuditorAsync(app);

        var (status, _) = await GetAsync(auditor, $"/api/v1/audit-events?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task VerifyReportsTheHeadAndThenTheBreak()
    {
        await using var app = await StartAsync(events: 3);
        using var auditor = await AuditorAsync(app);
        var chain = await ChainAsync(app.Db);

        var (_, intact) = await GetAsync(auditor, "/api/v1/audit-events/verify");
        await using (var owner = await app.Db.OpenAsMigratorAsync())
        {
            await Sql.ExecAsync(owner, "UPDATE audit_events SET data = '{\"i\": 9}' WHERE seq = $1", chain[1].Seq);
        }
        var (_, broken) = await GetAsync(auditor, "/api/v1/audit-events/verify");

        Assert.True(intact.GetProperty("valid").GetBoolean());
        Assert.Equal(3, intact.GetProperty("checked").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(chain[2].Hash), intact.GetProperty("headHash").GetString());
        Assert.False(broken.GetProperty("valid").GetBoolean());
        Assert.Equal(chain[1].Seq, broken.GetProperty("brokenAt").GetProperty("seq").GetInt64());
        Assert.Equal("contents_changed", broken.GetProperty("brokenAt").GetProperty("reason").GetString());
    }
}
