using System.Net;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.GitHub;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.GitHub;

public sealed class GitHubSystemEndpointTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new();

    private async Task<AuthTestApp> StartAsync() => new(await (await postgres.CreateDatabaseAsync()).MigrateAsync());

    private static async Task<HttpClient> SignedInAsync(AuthTestApp app, string email, string role)
    {
        var (_, key) = await app.CreateUserAsync(email, role, totp: role == Roles.Admin);
        var browser = app.Browser();
        await browser.SignInAsync(email, key);
        return browser;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient admin, string path, object body) =>
        await admin.PostJsonAsync(path, body, await admin.SignedInCsrfAsync());

    private static async Task<Guid> CreateGitHubSystemAsync(HttpClient admin)
    {
        using var created = await PostAsync(admin, "/api/v1/systems", new { name = "GitHub acme", kind = "github", installationId = FakeGitHub.Installation });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.JsonAsync()).GetProperty("id").GetGuid();
    }

    [Theory]
    [InlineData("github", null)]
    [InlineData("github", 0L)]
    [InlineData("csv", 42L)]
    public async Task KindAndInstallationMustGoTogether(string kind, long? installationId)
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAsync(app, "admin@example.test", Roles.Admin);

        using var response = await PostAsync(admin, "/api/v1/systems", new { name = "X", kind, installationId });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task OneSystemPerInstallation()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        await CreateGitHubSystemAsync(admin);

        using var again = await PostAsync(admin, "/api/v1/systems", new { name = "Same org", kind = "github", installationId = FakeGitHub.Installation });

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task ASyncIsQueuedOnceAndTheHistoryShowsItsResult()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        using var auditor = await SignedInAsync(app, "auditor@example.test", Roles.Auditor);
        var system = await CreateGitHubSystemAsync(admin);

        using var queued = await PostAsync(admin, $"/api/v1/systems/{system}/sync", new { });
        using var twice = await PostAsync(admin, $"/api/v1/systems/{system}/sync", new { });
        Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.Conflict), (queued.StatusCode, twice.StatusCode));

        // What the worker does with the queued job, against a synthetic organisation.
        var org = new OrgFixture();
        org.Owners.Add((1, "owner-1"));
        using (var github = org.Serve(_clock.GetUtcNow()))
        using (var client = github.Client(_clock))
        await using (var context = Context(app.Db))
        {
            var job = await context.Jobs.SingleAsync(Ct);
            await new GitHubSyncJob(context, new GitHubOrganisation(client), new AuditLog(context, _clock), _clock).RunAsync(job, Ct);
        }

        var runs = await (await auditor.GetAsync(Browsing.Url($"/api/v1/systems/{system}/sync-runs"), Ct)).JsonAsync();
        Assert.Equal("succeeded", runs[0].GetProperty("status").GetString());
        Assert.Equal(1, runs[0].GetProperty("counts").GetProperty("grantsAdded").GetInt32());
        var events = await ChainAsync(app.Db);
        Assert.Equal("system.synced", events[^1].Action);
        Assert.NotNull(events[^1].ActorUserId);
    }

    [Fact]
    public async Task ACsvSystemCannotBeSyncedFromGitHubAndAnUnknownOneIs404()
    {
        await using var app = await StartAsync();
        using var admin = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        using var csv = await PostAsync(admin, "/api/v1/systems", new { name = "Slack", kind = "csv" });
        var csvId = (await csv.JsonAsync()).GetProperty("id").GetGuid();

        using var csvSync = await PostAsync(admin, $"/api/v1/systems/{csvId}/sync", new { });
        using var unknown = await PostAsync(admin, $"/api/v1/systems/{Guid.CreateVersion7()}/sync", new { });

        Assert.Equal((HttpStatusCode.Conflict, HttpStatusCode.NotFound), (csvSync.StatusCode, unknown.StatusCode));
    }
}
