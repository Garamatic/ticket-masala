using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace TicketMasala.Web.Engine.Core;

public class EmailService : IEmailService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<EmailService> _logger;

    public EmailService(IConfiguration configuration, ILogger<EmailService> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task SendEmailAsync(string to, string subject, string body, bool isHtml = true)
    {
        await SendEmailAsync(new[] { to }, subject, body, isHtml);
    }

    public async Task SendEmailAsync(IEnumerable<string> to, string subject, string body, bool isHtml = true)
    {
        try
        {
            var smtpHost = _configuration["Email:SmtpHost"];
            var smtpPortString = _configuration["Email:SmtpPort"];
            var smtpUser = _configuration["Email:SmtpUser"];
            var smtpPass = _configuration["Email:SmtpPassword"];
            var configuredFromEmail = _configuration["Email:FromEmail"];
            var fromName = _configuration["Email:FromName"] ?? "Ticket Masala";

            // If SMTP is not configured, log and return
            if (string.IsNullOrEmpty(smtpHost) || string.IsNullOrEmpty(smtpUser))
            {
                _logger.LogWarning("Email service not configured. Email would have been sent to: {Recipients}", string.Join(", ", to));
                _logger.LogInformation("Email Subject: {Subject}", subject);
                _logger.LogInformation("Email Body: {Body}", body);
                return;
            }

            // Parse port with validation
            if (!int.TryParse(smtpPortString, out var smtpPort))
            {
                smtpPort = 587;
            }

            var fromEmail = string.IsNullOrWhiteSpace(configuredFromEmail)
                ? smtpUser
                : configuredFromEmail;

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(fromName, fromEmail));

            foreach (var recipient in to)
            {
                message.To.Add(MailboxAddress.Parse(recipient));
            }

            message.Subject = subject;

            var bodyBuilder = new BodyBuilder();
            if (isHtml)
            {
                bodyBuilder.HtmlBody = body;
            }
            else
            {
                bodyBuilder.TextBody = body;
            }
            message.Body = bodyBuilder.ToMessageBody();

            // Auto negotiates STARTTLS when the server advertises it and falls back to
            // plaintext otherwise. Hardcoding StartTls made every send fail against a
            // plain SMTP relay (the demo's Mailhog: "does not support the STARTTLS
            // extension"), so the portal's login mail could never be delivered.
            var securityMode = _configuration["Email:SmtpSecurity"]?.Trim();
            var socketOptions = Enum.TryParse<SecureSocketOptions>(securityMode, ignoreCase: true, out var parsed)
                ? parsed
                : SecureSocketOptions.Auto;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = new SmtpClient();
            await client.ConnectAsync(smtpHost, smtpPort, socketOptions, cts.Token);

            if (!string.IsNullOrEmpty(smtpUser) && !string.IsNullOrEmpty(smtpPass))
            {
                await client.AuthenticateAsync(smtpUser, smtpPass, cts.Token);
            }

            await client.SendAsync(message, cts.Token);
            await client.DisconnectAsync(true, cts.Token);

            _logger.LogInformation("Email sent successfully to {Recipients}", string.Join(", ", to));
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Email send timed out for recipients: {Recipients}", string.Join(", ", to));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email to {Recipients}", string.Join(", ", to));
            // Don't throw - email failures should not break the application flow
        }
    }
}
