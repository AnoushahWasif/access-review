using AccessReview.Core;
using AccessReview.Core.GitHub;

namespace AccessReview.Worker;

// A named class rather than top-level statements: the test project references both apps, and
// two top-level Programs would both be the global "Program".
internal static class Program
{
    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddAccessReviewWorker(builder.Configuration.GetConnectionString("App"), builder.Configuration["App:TimeZone"]);
        builder.Services.AddGitHub(builder.Configuration.GetSection("GitHub").Get<GitHubSettings>());
        using var host = builder.Build();
        SecretFile.WarnIfShared(
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AccessReview.Worker"),
            builder.Configuration["GitHub:PrivateKeyPath"], "GitHub:PrivateKeyPath");
        await host.RunAsync();
    }
}
