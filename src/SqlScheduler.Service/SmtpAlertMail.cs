using System.Net;
using System.Net.Mail;

namespace SqlScheduler.Service;

/// <summary>Your own SMTP server: the Smtp section of appsettings, one per install.</summary>
public sealed class SmtpOptions
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string FromAddress { get; set; } = "";
    public string FromName { get; set; } = "SqlScheduler";
    public IReadOnlyList<string> DefaultRecipients { get; set; } = Array.Empty<string>();
}

public interface IAlertMailSender
{
    /// <summary>False when nothing was sent because mail is off or has no recipients.</summary>
    Task<bool> SendAsync(string subject, string htmlBody, IReadOnlyList<string>? recipientsOverride = null, CancellationToken ct = default);
}

public sealed class SmtpAlertMailSender : IAlertMailSender
{
    private readonly SmtpOptions _options;
    private readonly ILogger<SmtpAlertMailSender> _logger;

    public SmtpAlertMailSender(SmtpOptions options, ILogger<SmtpAlertMailSender> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task<bool> SendAsync(string subject, string htmlBody, IReadOnlyList<string>? recipientsOverride = null, CancellationToken ct = default)
    {
        var recipients = recipientsOverride is { Count: > 0 } ? recipientsOverride : _options.DefaultRecipients;

        if (!_options.Enabled || string.IsNullOrWhiteSpace(_options.Host) || recipients.Count == 0)
        {
            _logger.LogInformation("Alert email skipped (SMTP not configured or no recipients): {Subject}", subject);
            return false;
        }

        using var client = new SmtpClient(_options.Host, _options.Port) { EnableSsl = _options.EnableSsl };
        if (!string.IsNullOrWhiteSpace(_options.UserName))
            client.Credentials = new NetworkCredential(_options.UserName, _options.Password);

        using var message = new MailMessage
        {
            From = new MailAddress(_options.FromAddress, _options.FromName),
            Subject = subject,
            Body = htmlBody,
            IsBodyHtml = true
        };
        foreach (var r in recipients) message.To.Add(r);

        await client.SendMailAsync(message, ct);
        return true;
    }
}
