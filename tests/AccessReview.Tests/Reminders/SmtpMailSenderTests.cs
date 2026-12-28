using System.Net.Mail;
using AccessReview.Core.Mail;

namespace AccessReview.Tests.Reminders;

public sealed class SmtpMailSenderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly OutgoingMail Mail = new(
        Guid.Parse("0197a4c0-0000-7000-8000-000000000001"), "lead@example.test", "Your access review is due soon",
        "Sign in to see them:\r\nhttps://reviews.example.test/reviews\r\n");

    private static SmtpMailSender Sender(FakeSmtp server, bool plaintext = true) =>
        new(new MailSettings { Host = "127.0.0.1", Port = server.Port, From = "reviews@example.test", AllowPlaintext = plaintext }, null);

    [Fact]
    public async Task AMessageArrivesWithItsHeadersAndLink()
    {
        await using var server = new FakeSmtp();

        await Sender(server).SendAsync(Mail, Ct);

        var message = Assert.Single(server.Messages);
        Assert.Contains("lead@example.test", message, StringComparison.Ordinal);
        Assert.Contains("Subject: Your access review is due soon", message, StringComparison.Ordinal);
        Assert.Contains("<0197a4c00000700080000000000000001@example.test>", message, StringComparison.Ordinal);
        Assert.Contains("Auto-Submitted: auto-generated", message, StringComparison.Ordinal);
        Assert.Contains("https://reviews.example.test/reviews", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerWithoutTlsGetsNothing()
    {
        await using var server = new FakeSmtp();

        await Assert.ThrowsAsync<SmtpException>(() => Sender(server, plaintext: false).SendAsync(Mail, Ct));

        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task ARefusedRecipientIsAnError()
    {
        await using var server = new FakeSmtp { RecipientReply = "550 no such mailbox" };

        await Assert.ThrowsAnyAsync<SmtpException>(() => Sender(server).SendAsync(Mail, Ct));

        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task AHungServerTimesOut()
    {
        await using var server = new FakeSmtp { Silent = true };
        var sender = Sender(server);
        sender.Timeout = TimeSpan.FromMilliseconds(300);

        await Assert.ThrowsAsync<TimeoutException>(() => sender.SendAsync(Mail, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }
}
