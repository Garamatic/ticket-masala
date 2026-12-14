using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketMasala.Domain.Common;
using TicketMasala.Domain.Entities;
using TicketMasala.Tests.TestHelpers;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Engine.GERDA.Estimating;
using TicketMasala.Web.Engine.GERDA.Sentiment;
using TicketMasala.Web.Engine.GERDA.Tickets.Lifecycle;
using TicketMasala.Web.Engine.Ingestion;
using TicketMasala.Web.Engine.Security;
using TicketMasala.Web.Infrastructure.Email;
using TicketMasala.Web.Observers;
using TicketMasala.Web.Services;
using Xunit;

namespace TicketMasala.Tests.IntegrationTests;

/// <summary>
/// T-05, the half a mocked lifecycle cannot see.
///
/// <see cref="EmailTicketProcessorTests"/> mocks <c>ITicketLifecycle</c>, so it
/// asserts the command that was built and never that the command can be executed.
/// The real lifecycle looks the customer up and answers "Customer not found" for
/// an id nobody has — which is exactly what the literal <c>system-email</c> was.
/// These tests run the real lifecycle over a real database.
/// </summary>
public class EmailIngestionAttributionTests : IDisposable
{
    private readonly DatabaseTestFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private TicketLifecycle CreateLifecycle() => new(
        _fixture.UnitOfWork,
        _fixture.UserRepository,
        Mock.Of<IAuditService>(),
        [Mock.Of<ITicketObserver>()],
        [Mock.Of<ICommentObserver>()],
        NoOpScrubber(),
        new SystemClock(),
        NullLogger<TicketLifecycle>.Instance);

    private static IPiiScrubberService NoOpScrubber()
    {
        var scrubber = new Mock<IPiiScrubberService>();
        scrubber.Setup(x => x.Scrub(It.IsAny<string>())).Returns<string>(s => s);
        return scrubber.Object;
    }

    private EmailTicketProcessor CreateProcessor() => new(
        CreateLifecycle(),
        _fixture.UnitOfWork,
        _fixture.TicketRepository,
        Mock.Of<IEstimatingService>(),
        Mock.Of<ISentimentAnalyzer>(),
        _fixture.UserRepository,
        new SystemClock(),
        NullLogger<EmailTicketProcessor>.Instance);

    [Fact]
    public async Task An_email_from_a_known_citizen_produces_a_ticket_owned_by_that_citizen()
    {
        var customer = await _fixture.SeedTestCustomerAsync(email: "citoyen@desgoffe.be");

        var email = new EmailContent(
            "Problème de collecte",
            "Le camion n'est pas passé.",
            "citoyen@desgoffe.be",
            new SenderVerdict(true, true, "dmarc", "dmarc=pass header.from=desgoffe.be"));

        var ticket = await CreateProcessor().ProcessEmailAsync(email, CancellationToken.None);

        Assert.Equal(customer.Id, ticket.CustomerId);
        Assert.NotEqual("system-email", ticket.CustomerId);

        var stored = await _fixture.TicketRepository.GetByIdAsync(ticket.Guid);
        Assert.NotNull(stored);
        Assert.Equal("Problème de collecte", stored!.Title);
        Assert.Contains("Sender-dmarc", stored.GerdaTags);
    }

    [Fact]
    public async Task A_second_message_from_the_same_address_reuses_the_customer()
    {
        var customer = await _fixture.SeedTestCustomerAsync(email: "habitant@desgoffe.be");

        var email = new EmailContent(
            "Éclairage public",
            "Le lampadaire est éteint depuis lundi.",
            "habitant@desgoffe.be",
            new SenderVerdict(true, true, "spf+dkim", "spf=pass dkim=pass"));

        var ticket = await CreateProcessor().ProcessEmailAsync(email, CancellationToken.None);

        Assert.Equal(customer.Id, ticket.CustomerId);
    }

    [Fact]
    public async Task A_forged_sender_never_reaches_the_lifecycle()
    {
        await _fixture.SeedTestCustomerAsync(email: "citoyen@desgoffe.be");

        var email = new EmailContent(
            "Facture urgente",
            "Virement immédiat.",
            "citoyen@desgoffe.be",
            SenderVerdict.Refuse("unauthenticated:spf=none dkim=none dmarc=none header.from=absent"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateProcessor().ProcessEmailAsync(email, CancellationToken.None));

        var tickets = await _fixture.TicketRepository.GetAllAsync();
        Assert.Empty(tickets);
    }
}
