using System.Net.Mail;

namespace AccessReview.Core.Mail;

/// <summary>The worker's <c>Mail</c> configuration section. With no host set, no email is sent.</summary>
public sealed class MailSettings
{
    public string? Host { get; set; }

    /// <summary>587 is mail submission with STARTTLS. Port 465 (TLS from the first byte) isn't supported.</summary>
    public int Port { get; set; } = 587;

    public string? From { get; set; }

    public string? Username { get; set; }

    /// <summary>A file, like every other secret (SR16), never the password itself.</summary>
    public string? PasswordPath { get; set; }

    /// <summary>For a mail catcher on the same machine, such as Mailpit. Refused together with a username.</summary>
    public bool AllowPlaintext { get; set; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Host) && string.IsNullOrWhiteSpace(From)
        && string.IsNullOrWhiteSpace(Username) && string.IsNullOrWhiteSpace(PasswordPath);

    /// <summary>Everything wrong with these settings, as messages that never include the password.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Host))
        {
            problems.Add("Mail:Host must name the mail server.");
        }
        if (Port is < 1 or > 65535 or 465)
        {
            problems.Add("Mail:Port must be a port that offers STARTTLS, usually 587. Port 465 isn't supported.");
        }
        if (!MailAddress.TryCreate(From, out _))
        {
            problems.Add("Mail:From must be an email address.");
        }
        if (string.IsNullOrWhiteSpace(Username) != string.IsNullOrWhiteSpace(PasswordPath))
        {
            problems.Add("Set Mail:Username and Mail:PasswordPath together, or neither.");
        }
        if (AllowPlaintext && !string.IsNullOrWhiteSpace(Username))
        {
            problems.Add("Mail:AllowPlaintext would send the password unencrypted. Remove it, or the username.");
        }
        return problems;
    }

    /// <summary>The password from its file, or null when no username is set.</summary>
    public string? ReadPassword()
    {
        if (string.IsNullOrWhiteSpace(PasswordPath))
        {
            return null;
        }
        string password;
        try
        {
            password = File.ReadAllText(PasswordPath).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Mail:PasswordPath points to a file that can't be read.", e);
        }
        return password.Length > 0
            ? password
            : throw new InvalidOperationException("Mail:PasswordPath points to an empty file.");
    }
}
