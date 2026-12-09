using AccessReview.Core.Audit;
using AccessReview.Core.GitHub;
using AccessReview.Core.Jobs;
using AccessReview.Core.Remediations;
using AccessReview.Core.Systems;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.GitHub;

public sealed class GitHubSyncJobTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new();

    private async Task<(TestDatabase Db, Guid System)> StartAsync(string kind = "github")
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        var system = Guid.CreateVersion7();
        await using var app = await db.OpenAsAppAsync();
        if (kind == "github")
        {
            await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind, github_installation_id) VALUES ($1, 'GitHub acme', 'github', $2)",
                system, FakeGitHub.Installation);
        }
        else
        {
            await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind) VALUES ($1, 'Acme CSV', 'csv')", system);
        }
        return (db, system);
    }

    private static OrgFixture Acme()
    {
        var org = new OrgFixture();
        org.Owners.Add((1, "owner-1"));
        org.Members.Add((2, "dev-2"));
        org.Outside.Add((4, "contractor-4"));
        org.Teams.Add(("platform", "Platform", [(1, "owner-1"), (2, "dev-2")]));
        return org;
    }

    private async Task SyncAsync(TestDatabase db, Guid system, OrgFixture org)
    {
        using var github = org.Serve(_clock.GetUtcNow());
        using var client = github.Client(_clock);
        await using var context = Context(db);
        var job = new Job { Kind = GitHubSyncJob.JobKind, Payload = $$"""{"systemId":"{{system}}"}""" };
        await new GitHubSyncJob(context, new GitHubOrganisation(client), new AuditLog(context, _clock), _clock).RunAsync(job, Ct);
    }

    /// <summary>(login, entitlement key, removed) for every grant, sorted.</summary>
    private static async Task<List<string>> GrantsAsync(TestDatabase db)
    {
        await using var context = Context(db);
        var rows = await (from g in context.Grants
                          join a in context.Accounts on g.AccountId equals a.Id
                          join e in context.Entitlements on g.EntitlementId equals e.Id
                          select new { a.ExternalId, a.Login, e.Key, Removed = g.RemovedAt != null }).ToListAsync(Ct);
        return rows.Select(r => $"{r.ExternalId}:{r.Login}:{r.Key}{(r.Removed ? ":removed" : "")}").Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>A revoke of one grant in an active campaign, with its remediation marked done.</summary>
    private static async Task<Guid> MarkedDoneAsync(TestDatabase db, Guid system, string externalId, string key)
    {
        var (user, campaign, item, remediation) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var app = await db.OpenAsAppAsync();
        await Sql.ExecAsync(app, "INSERT INTO users (id, email, normalized_email, role) VALUES ($1, 'lead@x.test', 'LEAD@X.TEST', 'member')", user);
        await Sql.ExecAsync(app, """
            INSERT INTO campaigns (id, name, status, due_on, created_by, activated_at, system_ids, snapshot_status, snapshot_at)
            VALUES ($1, 'Q1', 'active', current_date + 30, $2, now(), ARRAY[$3], 'ready', now())
            """, campaign, user, system);
        await Sql.ExecAsync(app, """
            INSERT INTO campaign_items (id, campaign_id, grant_id, system_name, account_login, account_external_id,
                entitlement_key, entitlement_display_name, privileged, reviewer_user_id, decision, decided_at, decided_by)
            SELECT $1, $2, g.id, 'GitHub acme', a.login, a.external_id, e.key, e.display_name, e.privileged, $3, 'revoke', now(), $3
            FROM grants g JOIN accounts a ON a.id = g.account_id JOIN entitlements e ON e.id = g.entitlement_id
            WHERE a.external_id = $4 AND e.key = $5
            """, item, campaign, user, externalId, key);
        await Sql.ExecAsync(app, """
            INSERT INTO remediations (id, campaign_item_id, grant_id, status, owner_user_id, due_on, marked_done_at)
            SELECT $1, id, grant_id, 'marked_done', $2, current_date + 14, now() FROM campaign_items WHERE id = $3
            """, remediation, user, item);
        return remediation;
    }

    private static async Task<Remediation> RemediationAsync(TestDatabase db, Guid id)
    {
        await using var context = Context(db);
        return await context.Remediations.AsNoTracking().SingleAsync(r => r.Id == id, Ct);
    }

    private static async Task<List<SyncRun>> RunsAsync(TestDatabase db)
    {
        await using var context = Context(db);
        return await context.SyncRuns.AsNoTracking().OrderBy(r => r.StartedAt).ToListAsync(Ct);
    }

    [Fact]
    public async Task AFirstSyncRecordsEveryRoleAndTeamAsGrants()
    {
        var (db, system) = await StartAsync();

        await SyncAsync(db, system, Acme());

        string[] expected =
        [
            "1:owner-1:org:owner", "1:owner-1:team:platform", "2:dev-2:org:member", "2:dev-2:team:platform",
            "4:contractor-4:org:outside_collaborator",
        ];
        Assert.Equal(expected, await GrantsAsync(db));
        await using var context = Context(db);
        var owner = await context.Entitlements.SingleAsync(e => e.Key == GitHubGrants.Owner, Ct);
        Assert.True(owner.Privileged);
        Assert.Equal("Team: Platform", await context.Entitlements.Where(e => e.Key == "team:platform").Select(e => e.DisplayName).SingleAsync(Ct));
        var run = Assert.Single(await RunsAsync(db));
        Assert.Equal((SyncRun.Succeeded, SyncRun.GithubFetch), (run.Status, run.Source));
        Assert.Equal("system.synced", Assert.Single(await ChainAsync(db)).Action);
    }

    [Fact]
    public async Task ARenameKeepsTheAccountAndALeftTeamIsMarkedRemoved()
    {
        var (db, system) = await StartAsync();
        await SyncAsync(db, system, Acme());
        var later = Acme();
        later.Members[0] = (2, "dev-two");
        later.Teams[0] = ("platform", "Platform Engineering", [(1, "owner-1")]);

        await SyncAsync(db, system, later);

        string[] expected =
        [
            "1:owner-1:org:owner", "1:owner-1:team:platform", "2:dev-two:org:member", "2:dev-two:team:platform:removed",
            "4:contractor-4:org:outside_collaborator",
        ];
        Assert.Equal(expected, await GrantsAsync(db));
        await using var context = Context(db);
        Assert.Equal(2, await context.Accounts.CountAsync(a => a.ExternalId == "2" || a.ExternalId == "1", Ct));
        Assert.Equal("Team: Platform Engineering", await context.Entitlements.Where(e => e.Key == "team:platform").Select(e => e.DisplayName).SingleAsync(Ct));
    }

    [Fact]
    public async Task AFetchThatFailsOnItsLastPageChangesNoGrantsAndRecordsWhy()
    {
        var (db, system) = await StartAsync();
        await SyncAsync(db, system, Acme());
        var before = await GrantsAsync(db);
        var broken = Acme();
        broken.Members.Clear();
        broken.LastPageFails = true;

        await Assert.ThrowsAsync<GitHubException>(() => SyncAsync(db, system, broken));

        Assert.Equal(before, await GrantsAsync(db));
        var failed = (await RunsAsync(db))[^1];
        Assert.Equal(SyncRun.Failed, failed.Status);
        Assert.Contains("403", failed.Error, StringComparison.Ordinal);
        Assert.Single(await ChainAsync(db));
    }

    [Fact]
    public async Task OnlyACompleteFetchWithoutTheGrantVerifiesItsRemediation()
    {
        var (db, system) = await StartAsync();
        await SyncAsync(db, system, Acme());
        var remediation = await MarkedDoneAsync(db, system, "2", "team:platform");
        var broken = Acme();
        broken.Teams[0] = ("platform", "Platform", [(1, "owner-1")]);
        broken.LastPageFails = true;
        var removed = Acme();
        removed.Teams[0] = ("platform", "Platform", [(1, "owner-1")]);

        await Assert.ThrowsAsync<GitHubException>(() => SyncAsync(db, system, broken));
        Assert.Equal(Remediation.MarkedDone, (await RemediationAsync(db, remediation)).Status);
        await SyncAsync(db, system, removed);

        var verified = await RemediationAsync(db, remediation);
        Assert.Equal((Remediation.Verified, (Guid?)(await RunsAsync(db))[^1].Id), (verified.Status, verified.VerifiedBySyncId));
        Assert.Equal("remediation.verified", Assert.Single(await ChainAsync(db), e => e.TargetId == remediation).Action);
    }

    [Fact]
    public async Task AFetchThatStillHasTheGrantReopensItsRemediation()
    {
        var (db, system) = await StartAsync();
        await SyncAsync(db, system, Acme());
        var remediation = await MarkedDoneAsync(db, system, "2", "team:platform");

        await SyncAsync(db, system, Acme());

        var reopened = await RemediationAsync(db, remediation);
        Assert.Equal((Remediation.Open, 1), (reopened.Status, reopened.TimesReopened));
    }

    [Fact]
    public async Task ASyncAlreadyRunningMeansThereIsNothingToDo()
    {
        var (db, system) = await StartAsync();
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "INSERT INTO sync_runs (id, system_id, source, status, started_at) VALUES ($1, $2, 'github_fetch', 'running', $3)",
                Guid.CreateVersion7(), system, _clock.GetUtcNow().AddMinutes(-1));
        }

        await SyncAsync(db, system, Acme());

        Assert.Single(await RunsAsync(db));
        Assert.Empty(await GrantsAsync(db));
    }

    [Fact]
    public async Task ARunLeftByADeadWorkerIsClosedAndTheSyncGoesAhead()
    {
        var (db, system) = await StartAsync();
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "INSERT INTO sync_runs (id, system_id, source, status, started_at) VALUES ($1, $2, 'github_fetch', 'running', $3)",
                Guid.CreateVersion7(), system, _clock.GetUtcNow().AddMinutes(-10));
        }

        await SyncAsync(db, system, Acme());

        var runs = await RunsAsync(db);
        Assert.Equal((SyncRun.Failed, SyncRun.Succeeded), (runs[0].Status, runs[1].Status));
        Assert.Contains("stopped", runs[0].Error, StringComparison.Ordinal);
        Assert.Equal(5, (await GrantsAsync(db)).Count);
    }

    [Fact]
    public async Task ACsvSystemIsNotSyncedFromGitHub()
    {
        var (db, system) = await StartAsync(kind: "csv");

        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(db, system, Acme()));

        Assert.Empty(await RunsAsync(db));
    }
}
