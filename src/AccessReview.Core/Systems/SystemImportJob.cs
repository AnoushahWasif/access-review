using System.Text.Json;
using AccessReview.Core.Csv;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Core.People;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Systems;

/// <summary>Runs an uploaded system export in the worker. Same shape as <see cref="PeopleImportJob"/>.</summary>
public sealed class SystemImportJob(AppDbContext db, SystemImport import) : IJobHandler
{
    public const string JobKind = "system.import";

    public string Kind => JobKind;

    public async Task RunAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var payload = JsonDocument.Parse(job.Payload);
        var uploadId = payload.RootElement.GetProperty("uploadId").GetGuid();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var upload = (await db.Uploads
            .FromSql($"SELECT * FROM uploads WHERE id = {uploadId} FOR UPDATE")
            .ToListAsync(cancellationToken)).Single();
        if (upload.Outcome is not null)
        {
            return;
        }

        using var content = new MemoryStream(upload.Content, writable: false);
        var parsed = SystemFile.Parse(CsvReader.Read(content, SystemFile.Columns));
        var outcome = await import.ApplyAsync(
            upload.SystemId!.Value, parsed, Convert.ToHexStringLower(upload.Sha256), upload.Confirm, upload.UploadedBy,
            cancellationToken);

        upload.Outcome = JsonSerializer.Serialize(outcome, PeopleImportJob.OutcomeJson);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
