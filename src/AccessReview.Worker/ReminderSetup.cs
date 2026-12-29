using AccessReview.Core;
using AccessReview.Core.Jobs;
using AccessReview.Core.Mail;
using AccessReview.Core.Reminders;

namespace AccessReview.Worker;

internal static class ReminderSetup
{
    /// <summary>
    /// With mail configured, checks the settings now, so a mistake stops the worker at startup instead of
    /// failing every reminder later. Without it, nothing is planned and nothing is sent.
    /// </summary>
    public static IServiceCollection AddReminders(
        this IServiceCollection services, MailSettings? settings, Uri? publicUrl, bool isDevelopment)
    {
        if (settings is null || settings.IsEmpty)
        {
            return services;
        }
        var problems = settings.Problems().ToList();
        if (!PublicUrl.IsValid(publicUrl, isDevelopment))
        {
            problems.Add("App:PublicUrl must be an absolute https URL with no query or fragment, the same as the web app's, for the link in reminders.");
        }
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        services.AddSingleton<IMailSender>(new SmtpMailSender(settings, settings.ReadPassword()));
        services.AddSingleton(new ReviewsLink(PublicUrl.Link(publicUrl!, "reviews")));
        services.AddScoped<ReminderPlanner>();
        services.AddScoped<IJobHandler, ReminderJob>();
        services.AddHostedService<ReminderLoop>();
        return services;
    }
}
