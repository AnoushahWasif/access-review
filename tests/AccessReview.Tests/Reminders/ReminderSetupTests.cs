using AccessReview.Core.Mail;
using AccessReview.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests.Reminders;

public sealed class ReminderSetupTests
{
    private static readonly Uri Url = new("https://reviews.example.test");

    private static MailSettings Good() => new() { Host = "smtp.example.test", From = "reviews@example.test" };

    private static string Refused(MailSettings settings, Uri? url = null) =>
        Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddReminders(settings, url ?? Url, isDevelopment: false)).Message;

    [Fact]
    public void WithoutMailSettingsNothingIsPlannedOrSent()
    {
        Assert.Empty(new ServiceCollection().AddReminders(null, null, isDevelopment: false));
        Assert.Empty(new ServiceCollection().AddReminders(new MailSettings(), null, isDevelopment: false));
    }

    [Fact]
    public void GoodSettingsRegisterTheSender()
    {
        using var services = new ServiceCollection().AddReminders(Good(), Url, isDevelopment: false).BuildServiceProvider();

        Assert.NotNull(services.GetRequiredService<IMailSender>());
    }

    [Fact]
    public void HalfConfiguredMailStopsTheWorkerAtStartup()
    {
        Assert.Contains("Mail:Host", Refused(new MailSettings { From = "reviews@example.test" }), StringComparison.Ordinal);
        Assert.Contains("Mail:From", Refused(new MailSettings { Host = "smtp.example.test" }), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(465)]
    [InlineData(70000)]
    public void APortWithoutStartTlsIsRefused(int port)
    {
        var settings = Good();
        settings.Port = port;

        Assert.Contains("Mail:Port", Refused(settings), StringComparison.Ordinal);
    }

    [Fact]
    public void AUsernameNeedsAPasswordFileAndEncryption()
    {
        var alone = Good();
        alone.Username = "reviews";
        Assert.Contains("Mail:PasswordPath", Refused(alone), StringComparison.Ordinal);

        var plaintext = Good();
        plaintext.Username = "reviews";
        plaintext.PasswordPath = "/run/secrets/mail";
        plaintext.AllowPlaintext = true;
        Assert.Contains("Mail:AllowPlaintext", Refused(plaintext), StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingOrEmptyPasswordFileIsRefusedWithoutNamingItsPath()
    {
        var settings = Good();
        settings.Username = "reviews";
        settings.PasswordPath = Path.Combine(Path.GetTempPath(), $"ar-mail-{Guid.NewGuid():N}");
        Assert.Contains("can't be read", Refused(settings), StringComparison.Ordinal);

        File.WriteAllText(settings.PasswordPath, "\n");
        try
        {
            var message = Refused(settings);
            Assert.Contains("empty", message, StringComparison.Ordinal);
            Assert.DoesNotContain(settings.PasswordPath, message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(settings.PasswordPath);
        }
    }

    [Theory]
    [InlineData("http://reviews.example.test")]
    [InlineData("https://reviews.example.test/?a=b")]
    [InlineData("/reviews")]
    public void TheLinkNeedsAPublicHttpsAddress(string url)
    {
        Assert.Contains("App:PublicUrl", Refused(Good(), new Uri(url, UriKind.RelativeOrAbsolute)), StringComparison.Ordinal);
    }
}
