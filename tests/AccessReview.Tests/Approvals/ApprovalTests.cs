using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Tests.Reviews;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Approvals;

/// <summary>Two-person approval (#3), with App:RequireApproval on unless a test says otherwise.</summary>
public sealed class ApprovalTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly (string, string)[] On = [("App:RequireApproval", "true")];

    /// <summary>The review setup plus a second Admin, "second".</summary>
    private sealed class Two(ReviewSetup s, HttpClient second, Guid secondId) : IAsyncDisposable
    {
        public ReviewSetup S { get; } = s;
        public HttpClient Second { get; } = second;
        public Guid SecondId { get; } = secondId;

        public async ValueTask DisposeAsync()
        {
            Second.Dispose();
            await S.DisposeAsync();
        }
    }

    private async Task<Two> StartAsync(TimeProvider? clock = null, string status = "active")
    {
        var s = await CreateAsync(postgres, status, settings: On,
            configureServices: clock is null ? null : services => services.AddSingleton(clock));
        var (second, secondId) = await SignedInAsync(s.App, "second@example.test", Roles.Admin);
        return new Two(s, second, secondId);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpMethod method, HttpClient browser, string path, object body)
    {
        using var request = new HttpRequestMessage(method, Browsing.Url(path)) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-XSRF-TOKEN", await browser.SignedInCsrfAsync());
        return await browser.SendAsync(request, Ct);
    }

    private static Task<HttpResponseMessage> CloseAsync(ReviewSetup s, string reason = "Audit moved forward") =>
        PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/close", new { reason });

    private static Task<HttpResponseMessage> MoveItemAsync(ReviewSetup s, Guid item, Guid to) =>
        SendAsync(HttpMethod.Put, s.Admin, $"/api/v1/campaigns/{s.Campaign}/items/{item}/reviewer", new { reviewerUserId = to, reason = "On leave" });

    private static Task<HttpResponseMessage> MoveAllAsync(ReviewSetup s, Guid to) =>
        PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/reassign", new { fromUserId = s.LeadId, reviewerUserId = to, reason = "On leave" });

    private static Task<HttpResponseMessage> ChangeUserAsync(HttpClient browser, Guid user, object change) =>
        SendAsync(HttpMethod.Patch, browser, $"/api/v1/users/{user}", change);

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient browser, Guid id) =>
        PostAsync(browser, $"/api/v1/approvals/{id}/approve", new { });

    private static Task<HttpResponseMessage> RejectAsync(HttpClient browser, Guid id) =>
        PostAsync(browser, $"/api/v1/approvals/{id}/reject", new { });

    /// <summary>Checks the action was held, and returns the request's id.</summary>
    private static async Task<Guid> HeldAsync(Task<HttpResponseMessage> action)
    {
        using var response = await action;
        Is(HttpStatusCode.Accepted, response);
        return (await response.JsonAsync()).GetProperty("approvalId").GetGuid();
    }

    private static async Task ExpectAsync(HttpStatusCode expected, Task<HttpResponseMessage> action)
    {
        using var response = await action;
        Is(expected, response);
    }

    private static async Task<List<JsonElement>> ListAsync(HttpClient browser) =>
        [.. (await browser.GetFromJsonAsync<JsonElement>(Browsing.Url("/api/v1/approvals"), Ct)).GetProperty("requests").EnumerateArray()];

    private static async Task<string> CampaignStatusAsync(ReviewSetup s)
    {
        await using var context = Context(s.App.Db);
        return (await context.Campaigns.AsNoTracking().SingleAsync(Ct)).Status;
    }

    private static async Task<int> HeldByAsync(ReviewSetup s, Guid reviewer)
    {
        await using var context = Context(s.App.Db);
        return await context.CampaignItems.CountAsync(i => i.ReviewerUserId == reviewer, Ct);
    }

    [Fact]
    public async Task ClosingEarlyWaitsForTheSecondAdminAndThenCloses()
    {
        await using var two = await StartAsync();
        var s = two.S;

        var id = await HeldAsync(CloseAsync(s));

        Assert.Equal("active", await CampaignStatusAsync(s));
        var waiting = Assert.Single(await ListAsync(two.Second));
        Assert.Equal(("campaign_close", "pending", "admin@example.test", "Q1 review", 4, "Audit moved forward"), (
            waiting.GetProperty("kind").GetString(), waiting.GetProperty("status").GetString(),
            waiting.GetProperty("requestedByEmail").GetString(), waiting.GetProperty("campaignName").GetString(),
            waiting.GetProperty("items").GetInt32(), waiting.GetProperty("reason").GetString()));

        await ExpectAsync(HttpStatusCode.OK, ApproveAsync(two.Second, id));

        await using var context = Context(s.App.Db);
        var campaign = await context.Campaigns.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(("closed", (Guid?)s.AdminId, "Audit moved forward"), (campaign.Status, campaign.ClosedBy, campaign.CloseReason));
        var events = await ChainAsync(s.App.Db);
        using var closed = JsonDocument.Parse(Assert.Single(events, e => e.Action == "campaign.closed").Data);
        Assert.Equal((two.SecondId, id), (closed.RootElement.GetProperty("approvedBy").GetGuid(), closed.RootElement.GetProperty("approvalId").GetGuid()));
        Assert.Equal(s.AdminId, Assert.Single(events, e => e.Action == "approval.requested").ActorUserId);
        Assert.Equal(two.SecondId, Assert.Single(events, e => e.Action == "approval.approved").ActorUserId);
        await ExpectAsync(HttpStatusCode.Conflict, ApproveAsync(two.Second, id));
    }

    [Fact]
    public async Task AFinishedReviewClosesWithoutAnyone()
    {
        await using var two = await StartAsync();
        var s = two.S;
        foreach (var item in new[] { s.Plain, s.Plain2, s.Flagged, s.Privileged })
        {
            await ExpectAsync(HttpStatusCode.OK, DecideAsync(s.Lead, item, await ETagAsync(s.Lead, item), "revoke"));
        }

        await ExpectAsync(HttpStatusCode.OK, CloseAsync(s));

        Assert.Equal("closed", await CampaignStatusAsync(s));
        Assert.Empty(await ListAsync(s.Admin));
    }

    [Fact]
    public async Task NobodyApprovesTheirOwnRequestAndTheDatabaseAgrees()
    {
        await using var two = await StartAsync();
        var s = two.S;
        var id = await HeldAsync(CloseAsync(s));

        await ExpectAsync(HttpStatusCode.Conflict, ApproveAsync(s.Admin, id));

        Assert.Equal("active", await CampaignStatusAsync(s));
        await using var db = await s.DbAsync();
        Assert.Equal("23514", await Sql.RefusedAsync(db,
            "UPDATE approvals SET status = 'approved', decided_by = requested_by, decided_at = now() WHERE id = $1", id));
    }

    [Fact]
    public async Task MembersAndAuditorsCantApprove()
    {
        await using var two = await StartAsync();
        using var auditor = (await SignedInAsync(two.S.App, "auditor@example.test", Roles.Auditor)).Browser;
        var id = await HeldAsync(CloseAsync(two.S));

        await ExpectAsync(HttpStatusCode.Forbidden, ApproveAsync(auditor, id));
        await ExpectAsync(HttpStatusCode.Forbidden, ApproveAsync(two.S.Lead, id));
        Assert.Single(await ListAsync(auditor));
        Assert.Equal("active", await CampaignStatusAsync(two.S));
    }

    [Theory]
    [InlineData("active")]
    [InlineData("draft")]
    public async Task MovingOneItemWaits(string status)
    {
        await using var two = await StartAsync(status: status);
        var s = two.S;

        var id = await HeldAsync(MoveItemAsync(s, s.Plain, s.OtherId));

        Assert.Equal(0, await HeldByAsync(s, s.OtherId));
        var waiting = Assert.Single(await ListAsync(two.Second));
        Assert.Equal(("lead@example.test", "other@example.test", "sam"), (
            waiting.GetProperty("fromEmail").GetString(), waiting.GetProperty("toEmail").GetString(),
            waiting.GetProperty("item").GetProperty("accountLogin").GetString()));
        await ExpectAsync(HttpStatusCode.OK, ApproveAsync(two.Second, id));
        Assert.Equal(1, await HeldByAsync(s, s.OtherId));
    }

    [Fact]
    public async Task MovingEverythingWaitsAndEachMoveNamesTheApprover()
    {
        await using var two = await StartAsync();
        var s = two.S;

        var id = await HeldAsync(MoveAllAsync(s, s.OtherId));

        Assert.Equal(0, await HeldByAsync(s, s.OtherId));
        await ExpectAsync(HttpStatusCode.OK, ApproveAsync(two.Second, id));
        Assert.Equal(4, await HeldByAsync(s, s.OtherId));
        var moves = (await ChainAsync(s.App.Db)).Where(e => e.Action == "campaign_item.reassigned").ToList();
        Assert.Equal(4, moves.Count);
        Assert.All(moves, e =>
        {
            using var data = JsonDocument.Parse(e.Data);
            Assert.Equal(two.SecondId, data.RootElement.GetProperty("approvedBy").GetGuid());
        });
    }

    [Fact]
    public async Task AnItemThatMovedMeanwhileIsntMovedByAnOldRequest()
    {
        await using var two = await StartAsync();
        var s = two.S;
        var one = await HeldAsync(MoveItemAsync(s, s.Plain, s.OtherId));
        var all = await HeldAsync(MoveAllAsync(s, s.AdminId));
        await ExpectAsync(HttpStatusCode.OK, ApproveAsync(two.Second, all));

        await ExpectAsync(HttpStatusCode.Conflict, ApproveAsync(two.Second, one));

        Assert.Equal(4, await HeldByAsync(s, s.AdminId));
        // Nothing happened, so it's still there to be rejected.
        await ExpectAsync(HttpStatusCode.OK, RejectAsync(two.Second, one));
    }

    [Fact]
    public async Task TheUsualChecksRunAgainWhenItsApproved()
    {
        await using var two = await StartAsync();
        var s = two.S;
        var id = await HeldAsync(MoveItemAsync(s, s.Plain, s.OtherId));
        // The new reviewer turns out to be Sam, whose access this is.
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE people SET user_id = $1 WHERE id = $2", s.OtherId, s.Sam);
        }

        await ExpectAsync(HttpStatusCode.Conflict, ApproveAsync(two.Second, id));

        Assert.Equal(0, await HeldByAsync(s, s.OtherId));
        Assert.Equal("pending", Assert.Single(await ListAsync(s.Admin)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task ASecondRequestForTheSameThingIsRefusedUntilTheFirstIsSettled()
    {
        await using var two = await StartAsync();
        var s = two.S;
        var first = await HeldAsync(CloseAsync(s));

        await ExpectAsync(HttpStatusCode.Conflict, CloseAsync(s, "Another reason"));
        await ExpectAsync(HttpStatusCode.OK, RejectAsync(s.Admin, first));
        var again = await HeldAsync(CloseAsync(s, "Another reason"));
        await ExpectAsync(HttpStatusCode.OK, RejectAsync(two.Second, again));

        Assert.Equal("active", await CampaignStatusAsync(s));
        Assert.Equal("rejected withdrawn", string.Join(' ', (await ListAsync(s.Admin)).Select(r => r.GetProperty("status").GetString())));
        await ExpectAsync(HttpStatusCode.Conflict, ApproveAsync(two.Second, first));
    }

    [Fact]
    public async Task TwoRequestsAtTheSameMomentLeaveOneWaiting()
    {
        await using var two = await StartAsync();

        var responses = await Task.WhenAll(CloseAsync(two.S), CloseAsync(two.S));

        Assert.Equal("Accepted Conflict", string.Join(' ', responses.Select(r => r.StatusCode.ToString()).Order(StringComparer.Ordinal)));
        foreach (var response in responses)
        {
            response.Dispose();
        }
        Assert.Single(await ListAsync(two.S.Admin));
    }

    [Fact]
    public async Task ApprovingAndWithdrawingAtTheSameMomentDoesOneOfThem()
    {
        await using var two = await StartAsync();
        var id = await HeldAsync(CloseAsync(two.S));

        var responses = await Task.WhenAll(ApproveAsync(two.Second, id), RejectAsync(two.S.Admin, id));

        var approved = responses[0].StatusCode == HttpStatusCode.OK;
        Assert.Equal(approved ? HttpStatusCode.Conflict : HttpStatusCode.OK, responses[1].StatusCode);
        Assert.Equal(approved ? "closed" : "active", await CampaignStatusAsync(two.S));
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task ARequestRunsOutAfterSevenDaysAndCanBeMadeAgain()
    {
        // Behind the real clock, so moving it forward doesn't end anyone's session.
        var clock = new RequestClock();
        await using var two = await StartAsync(clock);
        var s = two.S;
        clock.Offset = -TimeSpan.FromDays(8);
        var old = await HeldAsync(CloseAsync(s));
        clock.Offset = TimeSpan.Zero;

        await ExpectAsync(HttpStatusCode.Conflict, ApproveAsync(two.Second, old));
        Assert.Equal("expired", Assert.Single(await ListAsync(s.Admin)).GetProperty("status").GetString());

        var again = await HeldAsync(CloseAsync(s));
        await ExpectAsync(HttpStatusCode.OK, ApproveAsync(two.Second, again));
        Assert.Equal("closed", await CampaignStatusAsync(s));
    }

    private sealed class RequestClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("auditor")]
    public async Task InvitingAnAdminOrAuditorWaitsAndTheApproverGetsTheLink(string role)
    {
        await using var two = await StartAsync();
        var s = two.S;

        var id = await HeldAsync(PostAsync(s.Admin, "/api/v1/invitations", new { email = "new@example.test", role }));

        await using var context = Context(s.App.Db);
        Assert.Empty(await context.Invitations.ToListAsync(Ct));
        Assert.Equal("new@example.test", Assert.Single(await ListAsync(two.Second)).GetProperty("email").GetString());
        using var approved = await ApproveAsync(two.Second, id);
        Is(HttpStatusCode.OK, approved);
        Assert.StartsWith("https://reviews.example.test/accept#token=",
            (await approved.JsonAsync()).GetProperty("invitation").GetProperty("link").GetString(), StringComparison.Ordinal);
        var invitation = await context.Invitations.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((role, (Guid?)s.AdminId), (invitation.Role, invitation.CreatedBy));
        // Neither the address nor the token reaches the log.
        Assert.All(await ChainAsync(s.App.Db), e => Assert.DoesNotContain("example.test", e.Data, StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvitingAMemberDoesntWait()
    {
        await using var two = await StartAsync();

        await ExpectAsync(HttpStatusCode.Created,
            PostAsync(two.S.Admin, "/api/v1/invitations", new { email = "new@example.test", role = "member" }));
    }

    [Fact]
    public async Task GivingSomeoneMoreReachWaitsAndTakingItAwayDoesnt()
    {
        await using var two = await StartAsync();
        var s = two.S;

        var promote = await HeldAsync(ChangeUserAsync(s.Admin, s.OtherId, new { role = "auditor" }));
        Assert.Equal(Roles.Member, await RoleAsync(s, s.OtherId));
        await ExpectAsync(HttpStatusCode.OK, ApproveAsync(two.Second, promote));
        Assert.Equal(Roles.Auditor, await RoleAsync(s, s.OtherId));

        await ExpectAsync(HttpStatusCode.OK, ChangeUserAsync(s.Admin, s.OtherId, new { disabled = true }));
        await HeldAsync(ChangeUserAsync(s.Admin, s.OtherId, new { disabled = false }));
        await ExpectAsync(HttpStatusCode.OK, ChangeUserAsync(s.Admin, s.OtherId, new { role = "member" }));
        // As a member, coming back needs nobody.
        await ExpectAsync(HttpStatusCode.OK, ChangeUserAsync(s.Admin, s.OtherId, new { disabled = false }));
    }

    private static async Task<string> RoleAsync(ReviewSetup s, Guid user)
    {
        await using var context = Context(s.App.Db);
        return await context.Users.Where(u => u.Id == user).Select(u => u.Role).SingleAsync(Ct);
    }

    [Fact]
    public async Task ADisabledUserMadeAdminStillCantBeEnabledAlone()
    {
        await using var two = await StartAsync();
        var s = two.S;
        var (spare, _) = await s.App.CreateUserAsync("spare@example.test", totp: true);
        await ExpectAsync(HttpStatusCode.OK, ChangeUserAsync(s.Admin, spare.Id, new { disabled = true }));
        await ExpectAsync(HttpStatusCode.OK, ChangeUserAsync(s.Admin, spare.Id, new { role = "admin" }));

        await HeldAsync(ChangeUserAsync(s.Admin, spare.Id, new { disabled = false }));
    }

    [Fact]
    public async Task AUserWhoChangedMeanwhileIsntChangedByAnOldRequest()
    {
        await using var two = await StartAsync();
        var s = two.S;
        var id = await HeldAsync(ChangeUserAsync(s.Admin, s.OtherId, new { role = "auditor" }));
        await ExpectAsync(HttpStatusCode.OK, ChangeUserAsync(two.Second, s.OtherId, new { disabled = true }));

        await ExpectAsync(HttpStatusCode.Conflict, ApproveAsync(two.Second, id));

        Assert.Equal(Roles.Member, await RoleAsync(s, s.OtherId));
    }

    [Fact]
    public async Task DisablingTheOtherAdminsIsNoWayAround()
    {
        await using var two = await StartAsync();
        var s = two.S;
        await ExpectAsync(HttpStatusCode.OK, ChangeUserAsync(s.Admin, two.SecondId, new { disabled = true }));

        await ExpectAsync(HttpStatusCode.Conflict, CloseAsync(s));
        await ExpectAsync(HttpStatusCode.Conflict, MoveAllAsync(s, s.OtherId));
        await ExpectAsync(HttpStatusCode.Conflict,
            PostAsync(s.Admin, "/api/v1/invitations", new { email = "me-again@example.test", role = "admin" }));

        Assert.Equal("active", await CampaignStatusAsync(s));
        Assert.Empty(await ListAsync(s.Admin));
    }

    [Fact]
    public async Task ARequestFromSomeoneWhoIsNoLongerAnAdminCantBeApproved()
    {
        await using var two = await StartAsync();
        var id = await HeldAsync(CloseAsync(two.S));
        await ExpectAsync(HttpStatusCode.OK, ChangeUserAsync(two.Second, two.S.AdminId, new { role = "member" }));

        await ExpectAsync(HttpStatusCode.Conflict, ApproveAsync(two.Second, id));

        Assert.Equal("active", await CampaignStatusAsync(two.S));
        await ExpectAsync(HttpStatusCode.OK, RejectAsync(two.Second, id));
    }

    [Fact]
    public async Task TheEvidenceNamesBothAdmins()
    {
        await using var two = await StartAsync();
        var s = two.S;
        await ExpectAsync(HttpStatusCode.OK, ApproveAsync(two.Second, await HeldAsync(MoveItemAsync(s, s.Plain, s.OtherId))));
        await ExpectAsync(HttpStatusCode.OK, RejectAsync(two.Second, await HeldAsync(MoveItemAsync(s, s.Plain2, s.OtherId))));
        await ExpectAsync(HttpStatusCode.OK, ApproveAsync(two.Second, await HeldAsync(CloseAsync(s))));

        using var zip = new ZipArchive(new MemoryStream(
            await s.Admin.GetByteArrayAsync(Browsing.Url($"/api/v1/campaigns/{s.Campaign}/evidence"), Ct)));

        var moves = await ReadAsync(zip, "reassignments.csv");
        Assert.Contains($"admin@example.test,{s.AdminId},second@example.test,{two.SecondId},On leave", moves, StringComparison.Ordinal);
        Assert.Contains("approved by second@example\\.test", await ReadAsync(zip, "summary.md"), StringComparison.Ordinal);
        // The refused request is evidence too.
        Assert.Contains("approval.rejected", await ReadAsync(zip, "audit-events.jsonl"), StringComparison.Ordinal);
    }

    private static async Task<string> ReadAsync(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(await zip.GetEntry(name)!.OpenAsync(Ct));
        return await reader.ReadToEndAsync(Ct);
    }

    [Fact]
    public async Task WithTheSettingOffNothingWaits()
    {
        await using var s = await CreateAsync(postgres);

        await ExpectAsync(HttpStatusCode.OK, MoveItemAsync(s, s.Plain, s.OtherId));
        await ExpectAsync(HttpStatusCode.OK, CloseAsync(s));

        var list = await s.Admin.GetFromJsonAsync<JsonElement>(Browsing.Url("/api/v1/approvals"), Ct);
        Assert.False(list.GetProperty("required").GetBoolean());
        Assert.Empty(list.GetProperty("requests").EnumerateArray());
        await using var context = Context(s.App.Db);
        Assert.False(await context.Approvals.AnyAsync(a => a.Status == Approval.Pending, Ct));
    }
}
