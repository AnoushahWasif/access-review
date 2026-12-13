using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessReview.Core;
using AccessReview.Core.Audit;
using AccessReview.Core.Jobs;
using AccessReview.Core.People;
using AccessReview.Core.Uploads;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.People;

public sealed class PeopleImportJobTests(PostgresFixture postgres)
{
    private const string Header = "employee_id,email,name,department,manager_employee_id,status,end_date\n";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(TestDatabase Db, Guid Admin)> NewDatabaseAsync()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        var admin = Guid.CreateVersion7();
        await using var app = await db.OpenAsAppAsync();
        await Sql.ExecAsync(app, "INSERT INTO users (id, email, normalized_email, role) VALUES ($1, 'a@x.test', 'A@X.TEST', 'admin')", admin);
        return (db, admin);
    }

    /// <summary>What the upload endpoint does: the file and its job, saved together.</summary>
    private static async Task<Job> UploadAsync(TestDatabase db, Guid admin, string rows, bool confirm = false)
    {
        await using var context = Context(db);
        var content = Encoding.UTF8.GetBytes(Header + rows);
        var uploadId = Guid.CreateVersion7();
        var job = new JobQueue(context, TimeProvider.System).Enqueue(PeopleImportJob.JobKind, new { uploadId });
        context.Uploads.Add(new Upload
        {
            Id = uploadId,
            Kind = Upload.People,
            FileName = "people.csv",
            Sha256 = SHA256.HashData(content),
            Content = content,
            Confirm = confirm,
            UploadedBy = admin,
            JobId = job.Id,
        });
        await context.SaveChangesAsync(Ct);
        return job;
    }

    private static async Task<JsonElement> RunAsync(TestDatabase db, Job job)
    {
        await using (var context = Context(db))
        {
            var import = new PeopleImport(context, new AuditLog(context, TimeProvider.System), new OrgCalendar(TimeZoneInfo.Utc, TimeProvider.System));
            await new PeopleImportJob(context, import).RunAsync(job, Ct);
        }
        await using var check = Context(db);
        var outcome = await check.Uploads.Where(u => u.JobId == job.Id).Select(u => u.Outcome).SingleAsync(Ct);
        return JsonDocument.Parse(outcome!).RootElement;
    }

    private static async Task<int> PeopleCountAsync(TestDatabase db)
    {
        await using var context = Context(db);
        return await context.People.CountAsync(Ct);
    }

    [Fact]
    public async Task AValidUploadIsImportedAndItsOutcomeStored()
    {
        var (db, admin) = await NewDatabaseAsync();
        var job = await UploadAsync(db, admin, "E1,a@x.test,A,,,active,\nE2,b@x.test,B,,E1,active,\n");

        var outcome = await RunAsync(db, job);

        Assert.Equal(ImportStatus.Applied, outcome.GetProperty("status").GetString());
        Assert.Equal(2, outcome.GetProperty("counts").GetProperty(PeopleImport.Added).GetInt32());
        Assert.Equal(2, await PeopleCountAsync(db));
        Assert.Equal(admin, Assert.Single(await ChainAsync(db)).ActorUserId);
    }

    [Fact]
    public async Task ARejectedUploadStoresEveryProblemAndImportsNothing()
    {
        var (db, admin) = await NewDatabaseAsync();
        var job = await UploadAsync(db, admin, "E1,a@x.test,A,,E9,active,\nE2,,B,,,active,\n");

        var outcome = await RunAsync(db, job);

        Assert.Equal(ImportStatus.Rejected, outcome.GetProperty("status").GetString());
        Assert.Equal(2, outcome.GetProperty("problems").GetArrayLength());
        Assert.Equal(0, await PeopleCountAsync(db));
    }

    [Fact]
    public async Task ARetriedJobDoesNotImportTwice()
    {
        var (db, admin) = await NewDatabaseAsync();
        var job = await UploadAsync(db, admin, "E1,a@x.test,A,,,active,\n");

        var first = await RunAsync(db, job);
        var second = await RunAsync(db, job);

        Assert.Equal(first.GetRawText(), second.GetRawText());
        Assert.Single(await ChainAsync(db));
    }

    [Fact]
    public async Task TheConfirmFlagTravelsWithTheUpload()
    {
        var (db, admin) = await NewDatabaseAsync();
        const string four = "E1,a@x.test,A,,,active,\nE2,b@x.test,B,,,active,\nE3,c@x.test,C,,,active,\nE4,d@x.test,D,,,active,\n";
        await RunAsync(db, await UploadAsync(db, admin, four));
        const string two = "E1,a@x.test,A,,,active,\nE2,b@x.test,B,,,active,\n";

        var unconfirmed = await RunAsync(db, await UploadAsync(db, admin, two));
        var confirmed = await RunAsync(db, await UploadAsync(db, admin, two, confirm: true));

        Assert.Equal(ImportStatus.NeedsConfirm, unconfirmed.GetProperty("status").GetString());
        Assert.Equal(ImportStatus.Applied, confirmed.GetProperty("status").GetString());
        Assert.Equal(2, confirmed.GetProperty("counts").GetProperty(PeopleImport.MarkedLeft).GetInt32());
    }
}
