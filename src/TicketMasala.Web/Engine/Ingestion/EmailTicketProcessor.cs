using TicketMasala.Domain.Common;
using TicketMasala.Domain.Entities;
using TicketMasala.Domain.Repositories;
using TicketMasala.Web.Abstractions;
using TicketMasala.Web.Data;
using TicketMasala.Web.Engine.GERDA.Estimating;
using TicketMasala.Web.Engine.GERDA.Sentiment;
using TicketMasala.Web.Engine.GERDA.Tickets;
using TicketMasala.Web.Engine.GERDA.Tickets.Lifecycle;
using TicketMasala.Web.Infrastructure.Email;
using TicketMasala.Web.Repositories;

namespace TicketMasala.Web.Engine.Ingestion;

public record EmailContent(string Subject, string Body, string From, SenderVerdict Sender);

public interface IEmailTicketProcessor
{
    Task<Ticket> ProcessEmailAsync(EmailContent email, CancellationToken cancellationToken);
}

public class EmailTicketProcessor : IEmailTicketProcessor
{
    private readonly ITicketLifecycle _ticketLifecycle;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITicketRepository _ticketRepository;
    private readonly IEstimatingService _estimatingService;
    private readonly ISentimentAnalyzer _sentimentAnalyzer;
    private readonly IUserRepository _userRepository;
    private readonly ISystemClock _clock;
    private readonly ILogger<EmailTicketProcessor> _logger;

    public EmailTicketProcessor(
        ITicketLifecycle ticketLifecycle,
        IUnitOfWork unitOfWork,
        ITicketRepository ticketRepository,
        IEstimatingService estimatingService,
        ISentimentAnalyzer sentimentAnalyzer,
        IUserRepository userRepository,
        ISystemClock clock,
        ILogger<EmailTicketProcessor> logger)
    {
        _ticketLifecycle = ticketLifecycle;
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _ticketRepository = ticketRepository ?? throw new ArgumentNullException(nameof(ticketRepository));
        _estimatingService = estimatingService;
        _sentimentAnalyzer = sentimentAnalyzer;
        _userRepository = userRepository ?? throw new ArgumentNullException(nameof(userRepository));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger;
    }

    public async Task<Ticket> ProcessEmailAsync(EmailContent email, CancellationToken cancellationToken)
    {
        // Defence in depth: the ingestion loop already refused this message, and a
        // second refusal here means a future caller cannot skip the check (T-05).
        if (!email.Sender.Accepted)
        {
            throw new InvalidOperationException(
                $"Refusing email from '{email.From}': {email.Sender.Reason}");
        }

        var senderEmail = email.From.Trim();

        // 1. Analyze Sentiment / Urgency
        var (urgencyScore, sentimentLabel) = _sentimentAnalyzer.Analyze(email.Subject, email.Body);

        // 2. Attribute the ticket to the sender. Until now every ticket was filed
        //    under the literal id "system-email", which no customer has, so the
        //    lifecycle rejected every message with "Customer not found" — email
        //    ingestion created no tickets at all and said so once per cycle.
        var customer = await FindOrCreateCustomerAsync(senderEmail);

        // The context user must be a row that exists: `AuditLogEntry.UserId` is a
        // foreign key, so an invented "system" identity fails the whole insert
        // (SQLITE_CONSTRAINT_FOREIGNKEY) and the message is lost. The sender is the
        // actor for an emailed ticket, so the audit row names them.
        var result = await _ticketLifecycle.ExecuteAsync(
            new CreateTicketCommand(email.Body ?? "(No Content)", customer.Id, null, null, _clock.UtcNow.AddDays(7)),
            new TicketContext(customer.Id));

        if (!result.Success)
        {
            throw new InvalidOperationException(result.ErrorMessage ?? "Failed to create ticket from email");
        }

        var ticket = result.Ticket!;

        // Enhance with email-specific info (Update ticket returned from creation)
        ticket.Title = email.Subject ?? "(No Subject)";
        ticket.PriorityScore = urgencyScore;
        ticket.GerdaTags = $"Email-Ingested,Sentiment-{sentimentLabel},Sender-{email.Sender.Mechanism}";

        // Direct save - TODO: migrate to UpdateTicketCommand when it supports full field updates
        // For now, we lose PII scrubbing and observer notifications on email ingestion updates
        await _ticketRepository.UpdateAsync(ticket);
        await _unitOfWork.CommitAsync();

        _logger.LogInformation(
            "Created Ticket {TicketGuid} for '{Subject}' from {Sender} (verified: {Verified}; Priority: {Score:F1} - {Label})",
            ticket.Guid, email.Subject, senderEmail, email.Sender.Verified, urgencyScore, sentimentLabel);

        // 3. Estimate Effort
        try
        {
            await _estimatingService.EstimateComplexityAsync(ticket.Guid);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GERDA Estimating failed for ticket {TicketGuid}", ticket.Guid);
        }

        return ticket;
    }

    /// <summary>
    /// The customer a message belongs to, created on first contact.
    ///
    /// The account is created without a usable password, so mail alone cannot sign
    /// anybody in: the address still has to prove itself through the portal's
    /// single-use link (VULN-04) before it sees this ticket.
    /// </summary>
    private async Task<ApplicationUser> FindOrCreateCustomerAsync(string email)
    {
        var existing = await _userRepository.GetUserByEmailAsync(email);
        if (existing is not null)
        {
            return existing;
        }

        var localPart = email.Split('@')[0];
        var customer = new ApplicationUser
        {
            UserName = email,
            Email = email,
            FirstName = localPart.Length > 0 ? localPart : "Correspondent",
            LastName = "(email)",
            Phone = "",
            EmailConfirmed = true
        };

        var created = await _userRepository.CreateCustomerAsync(
            customer, Guid.NewGuid().ToString("N") + "aA1!");

        if (!created)
        {
            throw new InvalidOperationException($"Could not create a customer for '{email}'");
        }

        _logger.LogInformation("Created customer {Email} from an inbound message", email);
        return customer;
    }
}
