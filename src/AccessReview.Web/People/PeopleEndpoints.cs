using System.Security.Claims;
using System.Security.Cryptography;
using AccessReview.Core.Accounts;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Core.People;
using AccessReview.Core.Uploads;
using AccessReview.Web.Auth;
using AccessReview.Web.Uploads;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.People;

internal static class PeopleEndpoints
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    public static RouteGroupBuilder MapPeopleEndpoints(this IEndpointRouteBuilder app)
    {
        var people = app.MapGroup("/api/v1/people");
        people.MapPost("/import", ImportAsync)
            .RequireAuthorization(Policies.Admin)
            .RequireRateLimiting(AuthSetup.JobRateLimit);
        people.MapGet("", ListAsync).RequireAuthorization(Policies.AdminOrAuditor);
        return people;
    }

    /// <summary>Stores the file and queues its import; the worker does the parsing (threat D1).</summary>
    private static async Task<IResult> ImportAsync(
        HttpRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, JobQueue jobs,
        CancellationToken cancellationToken)
    {
        var (file, error) = await UploadForm.ReadAsync(request, cancellationToken);
        if (file is null)
        {
            return error!;
        }

        var uploadId = Guid.CreateVersion7();
        var job = jobs.Enqueue(PeopleImportJob.JobKind, new { uploadId });
        db.Uploads.Add(new Upload
        {
            Id = uploadId,
            Kind = Upload.People,
            FileName = file.FileName,
            Sha256 = SHA256.HashData(file.Content),
            Content = file.Content,
            Confirm = file.Confirm,
            UploadedBy = Guid.Parse(users.GetUserId(principal)!),
            JobId = job.Id,
        });
        // One SaveChanges: the upload and its job commit together.
        await db.SaveChangesAsync(cancellationToken);
        return Results.Accepted($"/api/v1/jobs/{job.Id}", new UploadAccepted(job.Id, uploadId));
    }

    private static async Task<IResult> ListAsync(
        AppDbContext db, int? page = null, int? pageSize = null, string? status = null,
        CancellationToken cancellationToken = default)
    {
        var size = pageSize ?? DefaultPageSize;
        var number = page ?? 1;
        if (size is < 1 or > MaxPageSize || number < 1
            || status is not (null or PersonStatus.Active or PersonStatus.Left))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["page"] = [$"page from 1, pageSize 1 to {MaxPageSize}, status active or left."],
            });
        }

        var query = db.People.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(p => p.Status == status);
        }
        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderBy(p => p.EmployeeId)
            .Skip((number - 1) * size).Take(size)
            .Select(p => new PersonView(p.Id, p.EmployeeId, p.Email, p.DisplayName, p.Department, p.ManagerId, p.Status, p.EndedOn))
            .ToListAsync(cancellationToken);
        return Results.Ok(new PersonPage(items, total, number, size));
    }
}

internal sealed record UploadAccepted(Guid JobId, Guid UploadId);

internal sealed record PersonView(
    Guid Id, string EmployeeId, string Email, string Name, string? Department, Guid? ManagerId, string Status, DateOnly? EndedOn);

internal sealed record PersonPage(IReadOnlyList<PersonView> Items, int Total, int Page, int PageSize);
