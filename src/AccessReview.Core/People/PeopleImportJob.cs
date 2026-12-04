using System.Text.Json;
using AccessReview.Core.Csv;
using AccessReview.Core.Database;
using AccessReview.Core.Uploads;
using AccessReview.Core.Jobs;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.People;

/// <summary>Runs an uploaded <c>people.csv</c> in the worker (threat D1).</summary>
public sealed class PeopleImportJob(AppDbContext db, PeopleImport import) : IJobHandler
{
    public const string JobKind = "people.import";

    public static readonly JsonSerializerOptions OutcomeJson = new(JsonSerializerDefaults.Web);

    public string Kind => JobKind;

    public async Task RunAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var payload = JsonDocument.Parse(job.Payload);
        var uploadId = payload.RootElement.GetProperty("uploadId").GetGuid();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // FOR UPDATE: if a crashed run is retried while the first is somehow still going, the
        // second waits here and then sees the outcome.
        // ToListAsync, not SingleAsync: anything composed on top would wrap FOR UPDATE in a subquery.
        var upload = (await db.Uploads
            .FromSql($"SELECT * FROM uploads WHERE id = {uploadId} FOR UPDATE")
            .ToListAsync(cancellationToken)).Single();
        if (upload.Outcome is not null)
        {
            // Already imported by an earlier run that died before marking the job done.
            return;
        }

        using var content = new MemoryStream(upload.Content, writable: false);
        var parsed = PeopleFile.Parse(CsvReader.Read(content, PeopleFile.Columns));
        var outcome = await import.ApplyAsync(parsed, upload.Confirm, upload.UploadedBy, upload.Id, cancellationToken);

        upload.Outcome = JsonSerializer.Serialize(outcome, OutcomeJson);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
