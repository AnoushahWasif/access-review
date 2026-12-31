using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AccessReview.Tests.Reviews;

/// <summary>
/// A campaign over one CSV system, owned by the Admin, with four items for the reviewer "lead":
/// Plain and Plain2 (no hints), Flagged (unlinked account) and Privileged. "other" is a second
/// member with no items. Admin and other are marked as having no HR record, so they can be given items;
/// lead is neither linked nor marked. Everyone signs in through the real app.
/// </summary>
internal sealed class ReviewSetup : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public required AuthTestApp App { get; init; }
    public required HttpClient Admin { get; init; }
    public required Guid AdminId { get; init; }
    public required HttpClient Lead { get; init; }
    public required Guid LeadId { get; init; }
    public required HttpClient Other { get; init; }
    public required Guid OtherId { get; init; }
    public Guid System { get; } = Guid.CreateVersion7();
    public Guid Campaign { get; } = Guid.CreateVersion7();
    public Guid Sam { get; } = Guid.CreateVersion7();
    public Guid Plain { get; } = Guid.CreateVersion7();
    public Guid Plain2 { get; } = Guid.CreateVersion7();
    public Guid Flagged { get; } = Guid.CreateVersion7();
    public Guid Privileged { get; } = Guid.CreateVersion7();

    public static async Task<ReviewSetup> CreateAsync(PostgresFixture postgres, string status = "active", int dueInDays = 30,
        Action<IServiceCollection>? configureServices = null, IEnumerable<(string Key, string Value)>? settings = null)
    {
        var app = new AuthTestApp(await (await postgres.CreateDatabaseAsync()).MigrateAsync(), configureServices, settings);
        var (admin, adminId) = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        var (lead, leadId) = await SignedInAsync(app, "lead@example.test", Roles.Member);
        var (other, otherId) = await SignedInAsync(app, "other@example.test", Roles.Member);
        var setup = new ReviewSetup
        {
            App = app,
            Admin = admin,
            AdminId = adminId,
            Lead = lead,
            LeadId = leadId,
            Other = other,
            OtherId = otherId,
        };
        await setup.SeedAsync(status, dueInDays);
        return setup;
    }

    public static async Task<(HttpClient Browser, Guid Id)> SignedInAsync(AuthTestApp app, string email, string role)
    {
        var (user, key) = await app.CreateUserAsync(email, role, totp: role == Roles.Admin);
        var browser = app.Browser();
        await browser.SignInAsync(email, key);
        return (browser, user.Id);
    }

    private async Task SeedAsync(string status, int dueInDays)
    {
        var sync = Guid.CreateVersion7();
        var kim = Guid.CreateVersion7();
        await using var db = await App.Db.OpenAsAppAsync();
        await Sql.ExecAsync(db, """
            INSERT INTO people (id, employee_id, email, display_name, status) VALUES
                ($1, 'E1', 'sam@example.test', 'Sam', 'active'),
                ($2, 'E2', 'kim@example.test', 'Kim', 'active')
            """, Sam, kim);
        await Sql.ExecAsync(db, "UPDATE users SET no_person = true WHERE id IN ($1, $2)", AdminId, OtherId);
        await Sql.ExecAsync(db, "INSERT INTO systems (id, name, kind, owner_user_id) VALUES ($1, 'AWS', 'csv', $2)", System, AdminId);
        await Sql.ExecAsync(db, """
            INSERT INTO sync_runs (id, system_id, source, status, finished_at, uploaded_file_sha256)
            VALUES ($1, $2, 'csv_upload', 'succeeded', now(), repeat('a', 64))
            """, sync, System);
        await Sql.ExecAsync(db, """
            INSERT INTO entitlements (id, system_id, key, display_name, privileged) VALUES
                (gen_random_uuid(), $1, 'ReadOnly', 'Read only', false),
                (gen_random_uuid(), $1, 'Admin', 'Administrator', true)
            """, System);
        await Sql.ExecAsync(db, """
            INSERT INTO accounts (id, system_id, external_id, login, person_id) VALUES
                (gen_random_uuid(), $1, 'A1', 'sam', $2),
                (gen_random_uuid(), $1, 'A2', 'kim', $3),
                (gen_random_uuid(), $1, 'A3', 'old-bot', NULL)
            """, System, Sam, kim);
        await Sql.ExecAsync(db, """
            INSERT INTO grants (id, account_id, entitlement_id, first_seen_sync_id, last_seen_sync_id)
            SELECT gen_random_uuid(), a.id, e.id, $1, $1 FROM accounts a JOIN entitlements e
                ON e.key = 'ReadOnly' OR (a.login = 'sam' AND e.key = 'Admin')
            """, sync);
        await Sql.ExecAsync(db, """
            INSERT INTO campaigns (id, name, status, due_on, created_by, activated_at, system_ids, snapshot_status, snapshot_at)
            VALUES ($1, 'Q1 review', $2, current_date + $3, $4, CASE WHEN $2 = 'draft' THEN NULL ELSE now() END,
                ARRAY[$5], 'ready', now())
            """, Campaign, status, dueInDays, AdminId, System);
        await Sql.ExecAsync(db, "INSERT INTO campaign_systems VALUES ($1, $2, $3)", Campaign, System, sync);
        await ItemAsync(db, Plain, "sam", "ReadOnly", Sam, "Sam", []);
        await ItemAsync(db, Plain2, "kim", "ReadOnly", kim, "Kim", []);
        await ItemAsync(db, Flagged, "old-bot", "ReadOnly", null, null, ["unlinked"]);
        await ItemAsync(db, Privileged, "sam", "Admin", Sam, "Sam", ["privileged"]);
    }

    private async Task ItemAsync(NpgsqlConnection db, Guid id, string login, string entitlement, Guid? person, string? name, string[] hints) =>
        await Sql.ExecAsync(db, """
            INSERT INTO campaign_items (id, campaign_id, grant_id, system_name, account_login, account_external_id,
                person_id, person_display_name, person_status, entitlement_key, entitlement_display_name,
                privileged, hints, reviewer_user_id)
            SELECT $1, $2, g.id, 'AWS', a.login, a.external_id, $3::uuid, $4::text, CASE WHEN $3::uuid IS NULL THEN NULL ELSE 'active' END,
                e.key, e.display_name, e.privileged, $5, $6
            FROM grants g JOIN accounts a ON a.id = g.account_id JOIN entitlements e ON e.id = g.entitlement_id
            WHERE a.login = $7 AND e.key = $8
            """, id, Campaign, person, name, hints, LeadId, login, entitlement);

    public async Task<NpgsqlConnection> DbAsync() => await App.Db.OpenAsAppAsync();

    /// <summary>The reviewer's own view of one item, from the list.</summary>
    public static async Task<JsonElement> MyItemAsync(HttpClient browser, Guid id)
    {
        var page = await browser.GetFromJsonAsync<JsonElement>(Browsing.Url("/api/v1/reviews/items?pageSize=200"), Ct);
        return page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);
    }

    public static async Task<string> ETagAsync(HttpClient browser, Guid id) =>
        (await MyItemAsync(browser, id)).GetProperty("etag").GetString()!;

    public static async Task<HttpResponseMessage> DecideAsync(
        HttpClient browser, Guid id, string? etag, string decision, string? reason = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Browsing.Url($"/api/v1/reviews/items/{id}/decision"))
        {
            Content = JsonContent.Create(new { decision, reason }),
        };
        request.Headers.Add("X-XSRF-TOKEN", await browser.SignedInCsrfAsync());
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }
        return await browser.SendAsync(request, Ct);
    }

    public static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string path, object body) =>
        await browser.PostJsonAsync(path, body, await browser.SignedInCsrfAsync());

    public static void Is(HttpStatusCode expected, HttpResponseMessage response) => Assert.Equal(expected, response.StatusCode);

    public async ValueTask DisposeAsync()
    {
        Admin.Dispose();
        Lead.Dispose();
        Other.Dispose();
        await App.DisposeAsync();
    }
}
