using System.Text.Json;
using AccessReview.Core.Database;
using AccessReview.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Jobs;

internal static class JobEndpoints
{
    public static RouteGroupBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var jobs = app.MapGroup("/api/v1/jobs").RequireAuthorization(Policies.Admin);
        jobs.MapGet("/{id:guid}", GetAsync);
        return jobs;
    }

    /// <summary>What the upload page polls: the job's state, then the import's outcome.</summary>
    private static async Task<IResult> GetAsync(Guid id, AppDbContext db, CancellationToken cancellationToken)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, cancellationToken);
        if (job is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such job");
        }
        var outcome = await db.Uploads.AsNoTracking().Where(u => u.JobId == id).Select(u => u.Outcome)
            .SingleOrDefaultAsync(cancellationToken);
        JsonElement? parsed = null;
        if (outcome is not null)
        {
            using var document = JsonDocument.Parse(outcome);
            parsed = document.RootElement.Clone();
        }
        return Results.Ok(new JobView(
            job.Id, job.Kind, job.Status, job.Attempts, job.LastError, job.CreatedAt, job.FinishedAt, parsed));
    }
}

internal sealed record JobView(
    Guid Id, string Kind, string Status, int Attempts, string? LastError, DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt, JsonElement? Outcome);
