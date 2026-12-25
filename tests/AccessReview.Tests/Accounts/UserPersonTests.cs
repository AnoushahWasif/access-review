using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Tests.Reviews;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Accounts;

// #91: an Admin says who a login belongs to when its email isn't in the HR data.
public sealed class UserPersonTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<HttpResponseMessage> PutAsync(ReviewSetup s, Guid user, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Browsing.Url($"/api/v1/users/{user}/person"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("X-XSRF-TOKEN", await s.Admin.SignedInCsrfAsync());
        return await s.Admin.SendAsync(request, Ct);
    }

    private static async Task<List<string>> ActionsAsync(ReviewSetup s) =>
        [.. (await ChainAsync(s.App.Db)).Select(e => e.Action).Where(a => a.Contains("person", StringComparison.Ordinal))];

    private static async Task<JsonElement> UserAsync(ReviewSetup s, Guid id)
    {
        var list = await s.Admin.GetFromJsonAsync<JsonElement>(Browsing.Url("/api/v1/users"), Ct);
        return list.EnumerateArray().Single(u => u.GetProperty("id").GetGuid() == id);
    }

    private static async Task<bool> LeadKnownAsync(ReviewSetup s)
    {
        var detail = await s.Admin.GetFromJsonAsync<JsonElement>(Browsing.Url($"/api/v1/campaigns/{s.Campaign}"), Ct);
        return detail.GetProperty("reviewers").EnumerateArray()
            .Single(r => r.GetProperty("userId").GetGuid() == s.LeadId).GetProperty("personKnown").GetBoolean();
    }

    [Fact]
    public async Task LinkingALoginStopsItsOwnReviewsAndSaysHowManyThereAre()
    {
        await using var s = await CreateAsync(postgres);
        Assert.False(await LeadKnownAsync(s));

        using var linked = await PutAsync(s, s.LeadId, new { employeeId = " E1 " });

        Is(HttpStatusCode.OK, linked);
        var body = await linked.JsonAsync();
        // Lead was reviewing two of Sam's grants, and is Sam.
        Assert.Equal(2, body.GetProperty("ownItems").GetInt32());
        Assert.Equal(("E1", "Sam"), (
            body.GetProperty("user").GetProperty("person").GetProperty("employeeId").GetString(),
            body.GetProperty("user").GetProperty("person").GetProperty("name").GetString()));
        Assert.True(await LeadKnownAsync(s));
        using var decided = await DecideAsync(s.Lead, s.Plain, await ETagAsync(s.Lead, s.Plain), "keep");
        Is(HttpStatusCode.Conflict, decided);

        // The same link again changes nothing and isn't audited twice.
        using var again = await PutAsync(s, s.LeadId, new { employeeId = "E1" });
        Is(HttpStatusCode.OK, again);
        Assert.Equal("user.person_linked", Assert.Single(await ActionsAsync(s)));
    }

    [Fact]
    public async Task ClosingOverSomeonesOwnItemsIsAConflictUntilTheyAreReassigned()
    {
        await using var s = await CreateAsync(postgres);
        using (var linked = await PutAsync(s, s.LeadId, new { employeeId = "E1" }))
        {
            Is(HttpStatusCode.OK, linked);
        }
        var close = $"/api/v1/campaigns/{s.Campaign}/close";

        using var refused = await PostAsync(s.Admin, close, new { reason = "Done" });
        Is(HttpStatusCode.Conflict, refused);
        Assert.Equal(2, (await refused.JsonAsync()).GetProperty("items").GetInt32());

        foreach (var item in new[] { s.Plain, s.Privileged })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, Browsing.Url($"/api/v1/campaigns/{s.Campaign}/items/{item}/reviewer"))
            {
                Content = JsonContent.Create(new { reviewerUserId = s.OtherId, reason = "Their own access" }),
            };
            request.Headers.Add("X-XSRF-TOKEN", await s.Admin.SignedInCsrfAsync());
            using var moved = await s.Admin.SendAsync(request, Ct);
            Is(HttpStatusCode.OK, moved);
        }
        using var closed = await PostAsync(s.Admin, close, new { reason = "Done" });
        Is(HttpStatusCode.OK, closed);
    }

    [Fact]
    public async Task ALinkCanMoveAndNoPersonClearsIt()
    {
        await using var s = await CreateAsync(postgres);
        foreach (var employee in new[] { "E1", "E2" })
        {
            using var linked = await PutAsync(s, s.LeadId, new { employeeId = employee });
            Is(HttpStatusCode.OK, linked);
        }
        Assert.Equal("E2", (await UserAsync(s, s.LeadId)).GetProperty("person").GetProperty("employeeId").GetString());

        using var none = await PutAsync(s, s.LeadId, new { noPerson = true });

        Is(HttpStatusCode.OK, none);
        var user = await UserAsync(s, s.LeadId);
        Assert.Equal((JsonValueKind.Null, true), (user.GetProperty("person").ValueKind, user.GetProperty("noPerson").GetBoolean()));
        // Checked and has no HR record, like a consultant: nothing left to warn about.
        Assert.True(await LeadKnownAsync(s));
        Assert.Equal("user.person_linked user.person_linked user.no_person", string.Join(' ', await ActionsAsync(s)));

        // Linking later takes the mark off again.
        using var back = await PutAsync(s, s.LeadId, new { employeeId = "E1" });
        Is(HttpStatusCode.OK, back);
        Assert.False((await UserAsync(s, s.LeadId)).GetProperty("noPerson").GetBoolean());
    }

    [Fact]
    public async Task AnAdminCantSetTheirOwnPerson()
    {
        await using var s = await CreateAsync(postgres);

        using var link = await PutAsync(s, s.AdminId, new { employeeId = "E2" });
        using var none = await PutAsync(s, s.AdminId, new { noPerson = true });

        Is(HttpStatusCode.Conflict, link);
        Is(HttpStatusCode.Conflict, none);
        Assert.Empty(await ActionsAsync(s));
    }

    [Fact]
    public async Task APersonWithAnotherLoginAnUnknownPersonAndAnUnknownUserAreRefused()
    {
        await using var s = await CreateAsync(postgres);
        using (var linked = await PutAsync(s, s.LeadId, new { employeeId = "E1" }))
        {
            Is(HttpStatusCode.OK, linked);
        }

        using var taken = await PutAsync(s, s.OtherId, new { employeeId = "E1" });
        using var unknown = await PutAsync(s, s.OtherId, new { employeeId = "E999" });
        using var both = await PutAsync(s, s.OtherId, new { employeeId = "E2", noPerson = true });
        using var missing = await PutAsync(s, Guid.CreateVersion7(), new { employeeId = "E2" });

        Assert.Equal(
            (HttpStatusCode.Conflict, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.NotFound),
            (taken.StatusCode, unknown.StatusCode, both.StatusCode, missing.StatusCode));
        Assert.Equal("E1", (await UserAsync(s, s.LeadId)).GetProperty("person").GetProperty("employeeId").GetString());
        Assert.Single(await ActionsAsync(s));
    }
}
