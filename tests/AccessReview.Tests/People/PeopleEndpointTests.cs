using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AccessReview.Core.Accounts;
using AccessReview.Core.Imports;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Web.Imports;
using AccessReview.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.People;

public sealed class PeopleEndpointTests(PostgresFixture postgres)
{
    private const string Header = "employee_id,email,name,department,manager_employee_id,status,end_date\n";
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

    private static async Task<HttpResponseMessage> UploadAsync(
        HttpClient browser, byte[] content, string fileName = "people.csv", bool confirm = false)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, UploadForm.FileField, fileName);
        if (confirm)
        {
            form.Add(new StringContent("true"), UploadForm.ConfirmField);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, Browsing.Url("/api/v1/people/import")) { Content = form };
        request.Headers.Add("X-XSRF-TOKEN", await browser.SignedInCsrfAsync());
        return await browser.SendAsync(request, Ct);
    }

    /// <summary>One step of the real worker, on the same database.</summary>
    private static async Task RunWorkerAsync(AuthTestApp app)
    {
        await using var worker = new ServiceCollection().AddLogging().AddAccessReviewWorker(app.Db.AppConnectionString)
            .BuildServiceProvider();
        Assert.True(await worker.GetRequiredService<WorkerLoop>().RunOnceAsync(Ct));
    }

    [Fact]
    public async Task AnUploadIsAcceptedRunByTheWorkerAndItsOutcomeIsVisible()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var accepted = await UploadAsync(admin, Encoding.UTF8.GetBytes(Header + "E1,a@x.test,A,,,active,\nE2,b@x.test,B,,E1,active,\n"));
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var jobId = (await accepted.JsonAsync()).GetProperty("jobId").GetGuid();
        Assert.Equal($"/api/v1/jobs/{jobId}", accepted.Headers.Location?.OriginalString);

        await RunWorkerAsync(app);
        var job = await (await admin.GetAsync(Browsing.Url($"/api/v1/jobs/{jobId}"), Ct)).JsonAsync();
        var people = await (await admin.GetAsync(Browsing.Url("/api/v1/people"), Ct)).JsonAsync();

        Assert.Equal("succeeded", job.GetProperty("status").GetString());
        Assert.Equal(ImportStatus.Applied, job.GetProperty("outcome").GetProperty("status").GetString());
        Assert.Equal(2, people.GetProperty("total").GetInt32());
        Assert.Equal("E1", people.GetProperty("items")[0].GetProperty("employeeId").GetString());
    }

    [Fact]
    public async Task TheFileIsKeptAsUploadedWithItsHashAndConfirmFlag()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var content = Encoding.UTF8.GetBytes(Header + "E1,a@x.test,A,,,active,\n");

        using (await UploadAsync(admin, content, fileName: "..\\..\\hr/people\u0001.csv", confirm: true))
        {
        }

        await using var context = Context(app.Db);
        var upload = await context.Uploads.SingleAsync(Ct);
        Assert.Equal(content, upload.Content);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(content), upload.Sha256);
        Assert.Equal(("people.csv", true), (upload.FileName, upload.Confirm));
    }

    [Fact]
    public async Task AFileOverFiveMegabytesIs413AndNothingIsStored()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var response = await UploadAsync(admin, new byte[Upload.MaxBytes + 1]);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        await using var context = Context(app.Db);
        Assert.Equal((0, 0), (await context.Uploads.CountAsync(Ct), await context.Jobs.CountAsync(Ct)));
    }

    [Fact]
    public async Task AFileOfExactlyFiveMegabytesIsAccepted()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var content = Encoding.UTF8.GetBytes(Header.PadRight(Upload.MaxBytes - 1) + "\n");

        using var response = await UploadAsync(admin, content);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task AnEmptyFileOrNoFileIs400()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var empty = await UploadAsync(admin, []);
        using var json = await admin.PostJsonAsync("/api/v1/people/import", new { file = "x" }, await admin.SignedInCsrfAsync());

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (empty.StatusCode, json.StatusCode));
    }

    [Fact]
    public async Task UploadsAreRateLimitedPerUser()
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);
        var content = Encoding.UTF8.GetBytes(Header);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
        {
            using var response = await UploadAsync(admin, content);
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(10), s => Assert.Equal(HttpStatusCode.Accepted, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[10]);
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=201")]
    [InlineData("status=gone")]
    public async Task BadPeopleQueriesAre400(string query)
    {
        await using var app = await StartAsync();
        using var admin = await AdminAsync(app);

        using var response = await admin.GetAsync(Browsing.Url($"/api/v1/people?{query}"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("people.csv", "people.csv")]
    [InlineData("C:\\Users\\hr\\people.csv", "people.csv")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("\u0007\u0000", "upload.csv")]
    [InlineData(null, "upload.csv")]
    public void FileNamesAreLabelsNotPaths(string? given, string kept)
    {
        Assert.Equal(kept, UploadForm.SafeName(given));
    }
}
