using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessReview.Core;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Csv;
using AccessReview.Core.Database;
using AccessReview.Core.Evidence;
using AccessReview.Core.Systems;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Tests.Reviews;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Evidence;

public sealed class EvidenceTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task DecideAllAndCloseAsync(ReviewSetup s)
    {
        foreach (var (item, decision, reason) in new[]
        {
            (s.Plain, "keep", (string?)null),
            (s.Plain2, "revoke", null),
            (s.Flagged, "revoke", null),
            (s.Privileged, "keep", "Break-glass account"),
        })
        {
            using var decided = await DecideAsync(s.Lead, item, await ETagAsync(s.Lead, item), decision, reason);
            Is(HttpStatusCode.OK, decided);
        }
        await CloseAsync(s, null);
    }

    private static async Task CloseAsync(ReviewSetup s, string? reason)
    {
        using var close = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/close", new { reason });
        Is(HttpStatusCode.OK, close);
    }

    private static async Task<Dictionary<string, byte[]>> ExportAsync(HttpClient browser, ReviewSetup s)
    {
        using var response = await browser.GetAsync(Browsing.Url($"/api/v1/campaigns/{s.Campaign}/evidence"), Ct);
        Is(HttpStatusCode.OK, response);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal($"evidence-{s.Campaign}.zip", response.Content.Headers.ContentDisposition?.FileName);
        return await UnzipAsync(await response.Content.ReadAsByteArrayAsync(Ct));
    }

    private static async Task<Dictionary<string, byte[]>> UnzipAsync(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        var files = new Dictionary<string, byte[]>();
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, Ct);
            files[entry.FullName] = copy.ToArray();
        }
        return files;
    }

    /// <summary>The CSV's rows after the header, without the BOM.</summary>
    private static List<string> Rows(Dictionary<string, byte[]> files, string name) =>
        [.. Encoding.UTF8.GetString(files[name].AsSpan(3)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1)];

    private static string Text(Dictionary<string, byte[]> files, string name) => Encoding.UTF8.GetString(files[name]);

    private static IReadOnlyList<CsvRow> Table(Dictionary<string, byte[]> files, string name, params string[] columns)
    {
        using var stream = new MemoryStream(files[name][3..]);
        var table = CsvReader.Read(stream, columns);
        Assert.True(table.Ok);
        return table.Rows;
    }

    [Fact]
    public async Task EveryEmailComesWithTheIdTheAuditEventsUse()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);

        var files = await ExportAsync(s.Admin, s);

        // The email is the one at export time; the id is what the audit events name and never changes (#113).
        var items = Table(files, EvidencePack.Items, "reviewer", "reviewer_id", "decided_by", "decided_by_id");
        Assert.All(items, i => Assert.Equal(
            ("lead@example.test", s.LeadId.ToString(), "lead@example.test", s.LeadId.ToString()),
            (i["reviewer"], i["reviewer_id"], i["decided_by"], i["decided_by_id"])));
        var remediations = Table(files, EvidencePack.Remediations, "owner", "owner_id");
        Assert.Equal(2, remediations.Count);
        Assert.All(remediations, r => Assert.Equal(("admin@example.test", s.AdminId.ToString()), (r["owner"], r["owner_id"])));
        var decided = Text(files, EvidencePack.AuditEvents).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("action").GetString() == "campaign_item.decided").ToList();
        Assert.Equal(4, decided.Count);
        Assert.All(decided, e => Assert.Equal(s.LeadId, e.GetProperty("actorUserId").GetGuid()));
    }

    [Fact]
    public async Task ThePackHasEveryFileAndTheManifestHashesMatchThem()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);

        var files = await ExportAsync(s.Admin, s);

        string[] names =
        [
            EvidencePack.Items, EvidencePack.Remediations, EvidencePack.AuditEvents, EvidencePack.Pace,
            EvidencePack.Reassignments, EvidencePack.Summary, EvidencePack.Manifest,
        ];
        Assert.Equal(names.Order(StringComparer.Ordinal), files.Keys.Order(StringComparer.Ordinal));
        using var manifest = JsonDocument.Parse(files[EvidencePack.Manifest]);
        var listed = manifest.RootElement.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(names.Length - 1, listed.Count);
        foreach (var file in listed)
        {
            var content = files[file.GetProperty("name").GetString()!];
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), file.GetProperty("sha256").GetString());
            Assert.Equal(content.Length, file.GetProperty("bytes").GetInt32());
        }
        Assert.Equal(4, Rows(files, EvidencePack.Items).Count);
        Assert.Equal(2, Rows(files, EvidencePack.Remediations).Count);
        Assert.Empty(Rows(files, EvidencePack.Reassignments));
    }

    [Fact]
    public async Task TheManifestRecordsTheAuditHeadWhichIsTheExportItself()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);

        var files = await ExportAsync(s.Admin, s);

        var chain = await ChainAsync(s.App.Db);
        var head = chain[^1];
        Assert.Equal(("campaign.evidence_exported", s.AdminId, s.Campaign), (head.Action, head.ActorUserId, head.TargetId!.Value));
        using var manifest = JsonDocument.Parse(files[EvidencePack.Manifest]);
        var recorded = manifest.RootElement.GetProperty("auditHead");
        Assert.Equal((head.Seq, Convert.ToHexStringLower(head.Hash)), (recorded.GetProperty("seq").GetInt64(), recorded.GetProperty("hash").GetString()));
        Assert.Contains(Convert.ToHexStringLower(head.Hash), Text(files, EvidencePack.Summary), StringComparison.Ordinal);

        // Every line matches the live chain, and only this campaign's events are there.
        var lines = Text(files, EvidencePack.AuditEvents).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(head.Seq, lines[^1].GetProperty("seq").GetInt64());
        Assert.DoesNotContain(lines, l => l.GetProperty("action").GetString()!.StartsWith("user.", StringComparison.Ordinal));
        Assert.Equal(4, lines.Count(l => l.GetProperty("action").GetString() == "campaign_item.decided"));
        foreach (var line in lines)
        {
            var live = Assert.Single(chain, e => e.Seq == line.GetProperty("seq").GetInt64());
            Assert.Equal(Convert.ToHexStringLower(live.Hash), line.GetProperty("hash").GetString());
            Assert.Equal(Convert.ToHexStringLower(live.PrevHash), line.GetProperty("prevHash").GetString());
        }
    }

    private static EvidencePack PackFor(AppDbContext context) =>
        new(context, new AuditLog(context, TimeProvider.System), new OrgCalendar(TimeZoneInfo.Utc, TimeProvider.System));

    private static List<JsonElement> Lines(Dictionary<string, byte[]> files) =>
        [.. Text(files, EvidencePack.AuditEvents).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)];

    private static async Task WriteEventAsync(ReviewSetup s, string action, string targetType, Guid target, CancellationToken ct)
    {
        await using var other = Context(s.App.Db);
        await using var transaction = await other.Database.BeginTransactionAsync(ct);
        await new AuditLog(other, TimeProvider.System).WriteAsync(s.AdminId, action, targetType, target, new { }, ct);
        await transaction.CommitAsync(ct);
    }

    // #112: the pack is read without the audit lock, so other writes go ahead meanwhile. One that touches
    // this campaign makes the export read again, so the pack still describes one moment.
    [Fact]
    public async Task AChangeWhileThePackIsReadDoesntWaitAndIsntLeftOut()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);
        await using var context = Context(s.App.Db);
        var remediation = await context.Remediations.AsNoTracking().OrderBy(r => r.Id).Select(r => r.Id).FirstAsync(Ct);
        var pack = PackFor(context);
        var attempts = new List<int>();
        pack.WhileReading = async (attempt, ct) =>
        {
            attempts.Add(attempt);
            if (attempt == 1)
            {
                // Under the lock this would wait for the export, which is waiting for it.
                var done = PostAsync(s.Admin, $"/api/v1/remediations/{remediation}/done", new { });
                Assert.Same(done, await Task.WhenAny(done, Task.Delay(TimeSpan.FromSeconds(10), ct)));
                using var response = await done;
                Is(HttpStatusCode.OK, response);
            }
        };

        var export = await pack.ExportAsync(s.Campaign, s.AdminId, Ct);

        Assert.Equal("1,2", string.Join(',', attempts));
        var files = await UnzipAsync(export.Zip);
        var row = Assert.Single(Table(files, EvidencePack.Remediations, "remediation_id", "status"), r => r["remediation_id"] == remediation.ToString());
        Assert.Equal("marked_done", row["status"]);
        var lines = Lines(files);
        Assert.Contains(lines, l => l.GetProperty("action").GetString() == "remediation.marked_done");
        var head = (await ChainAsync(s.App.Db))[^1];
        Assert.Equal(("campaign.evidence_exported", head.Seq), (lines[^1].GetProperty("action").GetString(), lines[^1].GetProperty("seq").GetInt64()));
    }

    [Fact]
    public async Task AChangeElsewhereDoesntMakeTheExportReadAgain()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);
        await using var context = Context(s.App.Db);
        var pack = PackFor(context);
        var attempts = new List<int>();
        pack.WhileReading = async (attempt, ct) =>
        {
            attempts.Add(attempt);
            await WriteEventAsync(s, "user.disabled", "user", s.LeadId, ct);
        };

        var export = await pack.ExportAsync(s.Campaign, s.AdminId, Ct);

        Assert.Equal("1", string.Join(',', attempts));
        var lines = Lines(await UnzipAsync(export.Zip));
        Assert.DoesNotContain(lines, l => l.GetProperty("action").GetString() == "user.disabled");
        var chain = await ChainAsync(s.App.Db);
        Assert.Equal(("user.disabled", "campaign.evidence_exported"), (chain[^2].Action, chain[^1].Action));
        Assert.Equal(chain[^1].Seq, lines[^1].GetProperty("seq").GetInt64());
    }

    [Fact]
    public async Task ACampaignThatKeepsChangingIsReadUnderTheLockInTheEnd()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);
        await using var context = Context(s.App.Db);
        var pack = PackFor(context);
        var attempts = new List<int>();
        pack.WhileReading = async (attempt, ct) =>
        {
            attempts.Add(attempt);
            await WriteEventAsync(s, "campaign.noted", "campaign", s.Campaign, ct);
        };

        var export = await pack.ExportAsync(s.Campaign, s.AdminId, Ct);

        Assert.Equal(Enumerable.Range(1, EvidencePack.SnapshotAttempts), attempts);
        var lines = Lines(await UnzipAsync(export.Zip));
        Assert.Equal(EvidencePack.SnapshotAttempts, lines.Count(l => l.GetProperty("action").GetString() == "campaign.noted"));
        Assert.Single(lines, l => l.GetProperty("action").GetString() == "campaign.evidence_exported");
        Assert.Equal("campaign.evidence_exported", lines[^1].GetProperty("action").GetString());
        // A retry writes nothing, so the live chain has one export event too.
        Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "campaign.evidence_exported");
    }

    [Fact]
    public async Task AFormulaInALoginIsExportedAsText()
    {
        await using var s = await CreateAsync(postgres);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE campaign_items SET account_login = '=HYPERLINK(\"x\")' WHERE id = $1", s.Plain2);
        }
        await DecideAllAndCloseAsync(s);

        var files = await ExportAsync(s.Admin, s);

        Assert.Contains(Rows(files, EvidencePack.Items), r => r.Contains(",\"'=HYPERLINK(\"\"x\"\")\",", StringComparison.Ordinal));
        Assert.Contains(Rows(files, EvidencePack.Remediations), r => r.Contains(",\"'=HYPERLINK(\"\"x\"\")\",", StringComparison.Ordinal));
        Assert.DoesNotContain(",=HYPERLINK", Text(files, EvidencePack.Items), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThirtyDecisionsInAMinuteShowInTheReviewersPace()
    {
        await using var s = await CreateAsync(postgres);
        // The same item flipped 30 times: each change is a decision.
        for (var i = 0; i < 30; i++)
        {
            using var decided = await DecideAsync(s.Lead, s.Plain, await ETagAsync(s.Lead, s.Plain), i % 2 == 0 ? "keep" : "revoke");
            Is(HttpStatusCode.OK, decided);
        }
        await CloseAsync(s, "Only one item was looked at");

        var files = await ExportAsync(s.Admin, s);

        var lead = Assert.Single(Rows(files, EvidencePack.Pace)).Split(',');
        Assert.Equal(("lead@example.test", s.LeadId.ToString(), "30", "30"), (lead[0], lead[1], lead[2], lead[6]));
    }

    [Fact]
    public async Task ReassignmentsAndAnEarlyCloseAreListedOnTheirOwn()
    {
        await using var s = await CreateAsync(postgres);
        using (var request = new HttpRequestMessage(HttpMethod.Put, Browsing.Url($"/api/v1/campaigns/{s.Campaign}/items/{s.Plain}/reviewer"))
        {
            Content = JsonContent.Create(new { reviewerUserId = s.OtherId, reason = "Lead, on leave" }),
        })
        {
            request.Headers.Add("X-XSRF-TOKEN", await s.Admin.SignedInCsrfAsync());
            using var moved = await s.Admin.SendAsync(request, Ct);
            Is(HttpStatusCode.OK, moved);
        }
        await CloseAsync(s, "Auditor visit moved forward");

        var files = await ExportAsync(s.Admin, s);

        var row = Assert.Single(Rows(files, EvidencePack.Reassignments));
        Assert.EndsWith(
            $",{s.Plain},AWS,sam,ReadOnly,lead@example.test,{s.LeadId},other@example.test,{s.OtherId},admin@example.test,{s.AdminId},,,\"Lead, on leave\"",
            row, StringComparison.Ordinal);
        var summary = Text(files, EvidencePack.Summary);
        Assert.Contains("- 4 items were not reviewed.", summary, StringComparison.Ordinal);
        Assert.Contains("- Reason given: Auditor visit moved forward", summary, StringComparison.Ordinal);
        Assert.Contains("1 items were moved to another reviewer", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AVerifiedRemediationShowsTheSyncThatProvedIt()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);
        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            "account_id,login,email,entitlement,privileged,last_login\nA1,sam,,ReadOnly,,\nA1,sam,,Admin,true,\n")))
        {
            await using var context = Context(s.App.Db);
            await new SystemImport(context, new AuditLog(context, TimeProvider.System), TimeProvider.System).ApplyAsync(
                s.System, SystemFile.Parse(CsvReader.Read(stream, SystemFile.Columns)), new string('b', 64), true, s.AdminId, Ct);
        }

        var files = await ExportAsync(s.Admin, s);

        var rows = Rows(files, EvidencePack.Remediations);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Contains(",verified,admin@example.test,", r, StringComparison.Ordinal));
        Assert.All(rows, r => Assert.Contains(",csv_upload,", r, StringComparison.Ordinal));
        Assert.Contains("2 verified by a sync", Text(files, EvidencePack.Summary), StringComparison.Ordinal);
        Assert.Equal(2, Text(files, EvidencePack.AuditEvents).Split('\n').Count(l => l.Contains("\"remediation.verified\"", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TypedTextCantAddLinksToTheSummary()
    {
        await using var s = await CreateAsync(postgres);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE campaigns SET name = '[Q1](https://evil.test) <img src=x>' WHERE id = $1", s.Campaign);
        }
        await DecideAllAndCloseAsync(s);

        var summary = Text(await ExportAsync(s.Admin, s), EvidencePack.Summary);

        Assert.Contains(@"# Access review evidence: \[Q1\]\(https://evil\.test\) \<img src=x\>", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAuditorCanExport()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);
        var (auditorUser, key) = await s.App.CreateUserAsync("auditor@example.test", Roles.Auditor);
        using var auditor = s.App.Browser();
        await auditor.SignInAsync("auditor@example.test", key);

        await ExportAsync(auditor, s);

        Assert.Equal(auditorUser.Id, (await ChainAsync(s.App.Db))[^1].ActorUserId);
    }

    [Fact]
    public async Task AnActiveCampaignHasNoEvidenceYet()
    {
        await using var s = await CreateAsync(postgres);

        using var response = await s.Admin.GetAsync(Browsing.Url($"/api/v1/campaigns/{s.Campaign}/evidence"), Ct);

        Is(HttpStatusCode.Conflict, response);
        Assert.DoesNotContain(await ChainAsync(s.App.Db), e => e.Action == "campaign.evidence_exported");
    }

    [Fact]
    public async Task AMemberCantExportEvenTheirOwnCampaign()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAndCloseAsync(s);

        using var response = await s.Lead.GetAsync(Browsing.Url($"/api/v1/campaigns/{s.Campaign}/evidence"), Ct);

        Is(HttpStatusCode.Forbidden, response);
    }
}
