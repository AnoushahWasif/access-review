using System.Security.Cryptography;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Core.Uploads;

namespace AccessReview.Web.Uploads;

internal sealed record UploadAccepted(Guid JobId, Guid UploadId);

internal static class UploadStore
{
    /// <summary>Saves the file and queues its import job in one SaveChanges, so neither exists without the other.</summary>
    public static async Task<IResult> QueueAsync(
        AppDbContext db, JobQueue jobs, UploadedFile file, string kind, Guid? systemId, string jobKind, Guid uploadedBy,
        CancellationToken cancellationToken)
    {
        var uploadId = Guid.CreateVersion7();
        var job = jobs.Enqueue(jobKind, new { uploadId });
        db.Uploads.Add(new Upload
        {
            Id = uploadId,
            Kind = kind,
            SystemId = systemId,
            FileName = file.FileName,
            Sha256 = SHA256.HashData(file.Content),
            Content = file.Content,
            Confirm = file.Confirm,
            UploadedBy = uploadedBy,
            JobId = job.Id,
        });
        await db.SaveChangesAsync(cancellationToken);
        return Results.Accepted($"/api/v1/jobs/{job.Id}", new UploadAccepted(job.Id, uploadId));
    }
}
