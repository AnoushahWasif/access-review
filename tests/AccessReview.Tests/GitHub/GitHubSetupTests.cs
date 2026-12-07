using System.Security.Cryptography;
using AccessReview.Core.GitHub;
using AccessReview.Core.Jobs;
using AccessReview.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests.GitHub;

public sealed class GitHubSetupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IJobHandler GitHubHandler(IServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetServices<IJobHandler>().Single(h => h.Kind == GitHubSyncJob.JobKind);

    [Fact]
    public async Task WithoutGitHubSettingsAGitHubJobSaysWhatToSet()
    {
        using var services = new ServiceCollection().AddGitHub(null).BuildServiceProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => GitHubHandler(services).RunAsync(new Job { Kind = GitHubSyncJob.JobKind, Payload = "{}" }, Ct));

        Assert.Contains("GitHub:AppId", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HalfConfiguredGitHubStopsTheWorkerAtStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddGitHub(new GitHubSettings { AppId = 7, PrivateKeyPath = "/nowhere/key.pem" }));

        Assert.Contains("doesn't exist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AGoodConfigurationRegistersTheClient()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ar-gh-{Guid.NewGuid():N}.pem");
        using (var rsa = RSA.Create(2048))
        {
            File.WriteAllText(path, rsa.ExportRSAPrivateKeyPem());
        }
        try
        {
            using var services = new ServiceCollection()
                .AddSingleton(TimeProvider.System)
                .AddGitHub(new GitHubSettings { AppId = 7, PrivateKeyPath = path })
                .BuildServiceProvider();

            Assert.NotNull(services.GetRequiredService<GitHubOrganisation>());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
