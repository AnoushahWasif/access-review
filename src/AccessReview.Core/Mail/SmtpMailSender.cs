using System.Net;
using System.Net.Mail;

namespace AccessReview.Core.Mail;

/// <summary>One plain-text email. The id becomes its Message-ID, so a mail system can spot a repeat.</summary>
public sealed record OutgoingMail(Guid Id, string To, string Subject, string Body);

public interface IMailSender
{
    Task SendAsync(OutgoingMail mail, CancellationToken cancellationToken);
}

/// <summary>
/// Sends through the organisation's mail server with .NET's own SMTP client. Unless plaintext is allowed,
/// it refuses a server that doesn't offer STARTTLS or whose certificate doesn't match (SR20).
/// </summary>
public sealed class SmtpMailSender(MailSettings settings, string? password) : IMailSender
{
    /// <summary>The client's own timeout covers only its synchronous calls, so this one is enforced here.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public async Task SendAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        var from = new MailAddress(settings.From!);
        using var message = new MailMessage(from, new MailAddress(mail.To))
        {
            Subject = mail.Subject,
            Body = mail.Body,
        };
        message.Headers.Add("Message-ID", $"<{mail.Id:N}@{from.Host}>");
        // Asks out-of-office replies not to answer.
        message.Headers.Add("Auto-Submitted", "auto-generated");

        using var client = new SmtpClient(settings.Host, settings.Port) { EnableSsl = !settings.AllowPlaintext };
        if (password is not null)
        {
            client.Credentials = new NetworkCredential(settings.Username, password);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            await client.SendMailAsync(message, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The mail server didn't finish within {Timeout.TotalSeconds:0} seconds.");
        }
    }
}
