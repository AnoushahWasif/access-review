using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Core.People;
using AccessReview.Core.Systems;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AccessReview.Worker;

internal static class WorkerSetup
{
    public static IServiceCollection AddAccessReviewWorker(this IServiceCollection services, string? connectionString)
    {
        // Same rule as the web app: refuse to start rather than fail on the first job.
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:App is not set.");
        }
        services.AddDbContext<AppDbContext>(options => AppDbContext.Configure(options, connectionString));
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<JobQueue>();
        services.AddScoped<AuditLog>();
        services.AddScoped<PeopleImport>();
        services.AddScoped<IJobHandler, PeopleImportJob>();
        services.AddScoped<SystemImport>();
        services.AddScoped<IJobHandler, SystemImportJob>();
        services.AddScoped<IJobHandler, CampaignSnapshotJob>();
        // One instance, both run by the host and reachable by tests.
        services.AddSingleton<WorkerLoop>();
        services.AddHostedService(provider => provider.GetRequiredService<WorkerLoop>());
        return services;
    }
}
