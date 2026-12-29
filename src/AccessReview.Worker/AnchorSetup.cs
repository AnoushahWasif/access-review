using AccessReview.Core.Audit;

namespace AccessReview.Worker;

internal static class AnchorSetup
{
    /// <summary>With a folder set, checks it can be written to now, so a wrong mount stops the worker at startup.</summary>
    public static IServiceCollection AddAuditAnchors(this IServiceCollection services, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return services;
        }
        if (AuditAnchors.WriteProblem(directory) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }
        services.AddSingleton(new AuditAnchors(directory));
        services.AddScoped<AuditAnchorWriter>();
        services.AddHostedService<AnchorLoop>();
        return services;
    }
}
