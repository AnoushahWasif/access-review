using AccessReview.Core;
using AccessReview.Core.GitHub;
using AccessReview.Core.Mail;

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
        builder.Services.AddReminders(
            builder.Configuration.GetSection("Mail").Get<MailSettings>(),
            builder.Configuration.GetValue<Uri>("App:PublicUrl"),
            builder.Environment.IsDevelopment());
        builder.Services.AddAuditAnchors(builder.Configuration["App:AnchorDirectory"]);
        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AccessReview.Worker");
        SecretFile.WarnIfShared(logger, builder.Configuration["GitHub:PrivateKeyPath"], "GitHub:PrivateKeyPath");
        SecretFile.WarnIfShared(logger, builder.Configuration["Mail:PasswordPath"], "Mail:PasswordPath");
        await host.RunAsync();
    }
}
