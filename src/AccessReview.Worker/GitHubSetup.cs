using AccessReview.Core.GitHub;
using AccessReview.Core.Jobs;

namespace AccessReview.Worker;

internal static class GitHubSetup
{
    /// <summary>
    /// With GitHub configured, checks the settings and loads the key now, so a bad key stops the
    /// worker at startup instead of failing every sync later. Without it, GitHub jobs fail saying what to set.
    /// </summary>
    public static IServiceCollection AddGitHub(this IServiceCollection services, GitHubSettings? settings)
    {
        if (settings is null || (settings.AppId == 0 && string.IsNullOrWhiteSpace(settings.PrivateKeyPath)))
        {
            services.AddScoped<IJobHandler, GitHubNotConfigured>();
            return services;
        }
        if (settings.Problems() is { Count: > 0 } problems)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        services.AddSingleton(GitHubAppKey.Load(settings.PrivateKeyPath!));
        services.AddSingleton(settings);
        services.AddSingleton(provider => new GitHubClient(
            // Connections recycle so a DNS change at GitHub is picked up within minutes.
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) }),
            provider.GetRequiredService<GitHubAppKey>(), settings, provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<GitHubOrganisation>();
        services.AddScoped<IJobHandler, GitHubSyncJob>();
        return services;
    }

    private sealed class GitHubNotConfigured : IJobHandler
    {
        public string Kind => GitHubSyncJob.JobKind;

        public Task RunAsync(Job job, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("GitHub isn't configured on the worker. Set GitHub:AppId and GitHub:PrivateKeyPath.");
    }
}
