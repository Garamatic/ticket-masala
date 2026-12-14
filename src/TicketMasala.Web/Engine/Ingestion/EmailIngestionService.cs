using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;
using TicketMasala.Web.Configuration;
using TicketMasala.Web.Infrastructure.Email;

namespace TicketMasala.Web.Engine.Ingestion;

public class EmailIngestionService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EmailIngestionService> _logger;
    private readonly IConfiguration _configuration;

    public EmailIngestionService(IServiceProvider serviceProvider, ILogger<EmailIngestionService> logger, IConfiguration configuration)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = _configuration.GetSection(EmailSettings.SectionName).Get<EmailSettings>();

        if (settings is not { Enabled: true })
        {
            // Off is the normal state for this stack: there is no mailbox in the
            // demo. Saying so once, at Information, is the whole log contribution.
            _logger.LogInformation(
                "Email ingestion is disabled (EmailSettings:Enabled is not true). No mailbox is polled.");
            return;
        }

        _logger.LogInformation("Email Ingestion Service started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessEmailsAsync(settings, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in email ingestion service");
            }

            // Five minutes by default; the end-to-end proof lowers it so the
            // whole path can be measured in seconds.
            var interval = TimeSpan.FromSeconds(Math.Max(1, settings.PollIntervalSeconds));
            await Task.Delay(interval, stoppingToken);
        }

        _logger.LogInformation("Email Ingestion Service stopped");
    }

    /// <summary>
    /// Decide what to do with one message, without touching IMAP or the database.
    ///
    /// Extracted so the decision can be tested against a real <see cref="MimeMessage"/>
    /// — including the case that matters: a forged <c>From:</c> with no
    /// authentication header at all (T-05).
    /// </summary>
    public static (EmailContent? Content, SenderVerdict Verdict) Classify(MimeMessage message, EmailSettings settings)
    {
        var from = message.From.Mailboxes.FirstOrDefault();
        var address = from?.Address ?? string.Empty;

        var authenticationResults = message.Headers
            .Where(h => string.Equals(h.Field, "Authentication-Results", StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Value ?? string.Empty)
            .ToList();

        var verdict = SenderAuthentication.Evaluate(
            address,
            authenticationResults,
            settings.RequireSenderAuthentication,
            settings.AllowedSenderDomains);

        if (!verdict.Accepted)
        {
            return (null, verdict);
        }

        var content = new EmailContent(
            message.Subject ?? "(no subject)",
            message.TextBody ?? message.HtmlBody ?? "",
            address,
            verdict);

        return (content, verdict);
    }

    private async Task ProcessEmailsAsync(EmailSettings settings, CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Host)
            || string.IsNullOrWhiteSpace(settings.Username)
            || string.IsNullOrWhiteSpace(settings.Password))
        {
            _logger.LogWarning("Email settings missing host or credentials, skipping ingestion.");
            return;
        }

        _logger.LogInformation("Connecting to IMAP server {Host}:{Port}...", settings.Host, settings.Port);

        try
        {
            using var client = new ImapClient();

            // Connect
            await client.ConnectAsync(settings.Host, settings.Port, settings.UseSsl, stoppingToken);

            // Authenticate
            await client.AuthenticateAsync(settings.Username, settings.Password, stoppingToken);

            _logger.LogInformation("Authenticated as {User}", settings.Username);

            // Open Inbox
            var inbox = client.Inbox;
            if (inbox == null)
            {
                _logger.LogWarning("IMAP inbox folder unavailable, skipping ingestion cycle.");
                return;
            }
            await inbox.OpenAsync(FolderAccess.ReadWrite, stoppingToken);

            // Search for unread messages
            var uids = await inbox.SearchAsync(SearchQuery.NotSeen, stoppingToken);
            _logger.LogInformation("Found {Count} unread messages", uids.Count);

            if (uids.Count == 0)
                return;

            // Create scope for DB Context and Processor
            using var scope = _serviceProvider.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<IEmailTicketProcessor>();

            foreach (var uid in uids)
            {
                var message = await inbox.GetMessageAsync(uid, stoppingToken);
                var (content, verdict) = Classify(message, settings);

                if (content is null)
                {
                    // Refused. Marked seen on purpose: leaving it unread would retry
                    // the same refused message every five minutes, forever, while
                    // the log line that explains it scrolls away.
                    _logger.LogWarning(
                        "email.rejected subject={Subject} from={From} reason={Reason}",
                        message.Subject, message.From, verdict.Reason);
                    await inbox.AddFlagsAsync(uid, MessageFlags.Seen, true, stoppingToken);
                    continue;
                }

                _logger.LogInformation(
                    "email.accepted subject={Subject} from={From} mechanism={Mechanism} verified={Verified}",
                    message.Subject, content.From, verdict.Mechanism, verdict.Verified);

                try
                {
                    await processor.ProcessEmailAsync(content, stoppingToken);

                    // Mark as seen only if successful
                    await inbox.AddFlagsAsync(uid, MessageFlags.Seen, true, stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to process email {Subject}", message.Subject);
                }
            }

            await client.DisconnectAsync(true, stoppingToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process emails via IMAP");
        }
    }
}
