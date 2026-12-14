using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using TicketMasala.Domain.Entities;
using TicketMasala.Domain.Repositories;
using TicketMasala.Web.Engine.GERDA.Estimating;
using TicketMasala.Web.Engine.GERDA.Sentiment;
using TicketMasala.Web.Engine.GERDA.Tickets.Lifecycle;
using TicketMasala.Web.Engine.Ingestion;
using TicketMasala.Web.Infrastructure.Email;
using TicketMasala.Web.Repositories;
using TicketMasala.Web.Services;
using Xunit;

namespace TicketMasala.Tests.UnitTests.Ingestion;

public class EmailTicketProcessorTests
{
    private readonly Mock<ITicketLifecycle> _mockTicketLifecycle;
    private readonly Mock<IUnitOfWork> _mockUnitOfWork;
    private readonly Mock<ITicketRepository> _mockTicketRepository;
    private readonly Mock<IEstimatingService> _mockEstimatingService;
    private readonly Mock<ISentimentAnalyzer> _mockSentimentAnalyzer;
    private readonly Mock<IUserRepository> _mockUserRepository;
    private readonly Mock<ILogger<EmailTicketProcessor>> _mockLogger;

    public EmailTicketProcessorTests()
    {
        _mockTicketLifecycle = new Mock<ITicketLifecycle>();
        _mockUnitOfWork = new Mock<IUnitOfWork>();
        _mockTicketRepository = new Mock<ITicketRepository>();
        _mockEstimatingService = new Mock<IEstimatingService>();
        _mockSentimentAnalyzer = new Mock<ISentimentAnalyzer>();
        _mockUserRepository = new Mock<IUserRepository>();
        _mockLogger = new Mock<ILogger<EmailTicketProcessor>>();
    }

    private static SenderVerdict Verified() => new(true, true, "dmarc", "dmarc=pass header.from=test.com");

    private EmailTicketProcessor CreateProcessor() => new(
        _mockTicketLifecycle.Object,
        _mockUnitOfWork.Object,
        _mockTicketRepository.Object,
        _mockEstimatingService.Object,
        _mockSentimentAnalyzer.Object,
        _mockUserRepository.Object,
        new SystemClock(),
        _mockLogger.Object);

    private ApplicationUser SeedSender(string email)
    {
        var customer = new ApplicationUser
        {
            Id = Guid.NewGuid().ToString(),
            UserName = email,
            Email = email,
            FirstName = "Existing",
            LastName = "Customer",
            EmailConfirmed = true
        };
        _mockUserRepository.Setup(x => x.GetUserByEmailAsync(email)).ReturnsAsync(customer);
        return customer;
    }

    [Fact]
    public async Task ProcessEmailAsync_CreatesTicketWithSentiment()
    {
        // Arrange
        var sender = SeedSender("user@test.com");
        var mockTicket = new Ticket { Guid = Guid.NewGuid(), Title = "URGENT: Database Down", GerdaTags = "" };
        _mockTicketLifecycle.Setup(x => x.ExecuteAsync(
                It.IsAny<CreateTicketCommand>(),
                It.IsAny<TicketContext>()))
            .ReturnsAsync(new TicketResult { Success = true, Ticket = mockTicket });

        _mockSentimentAnalyzer.Setup(a => a.Analyze(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((4.0, "Critical"));

        var email = new EmailContent("URGENT: Database Down", "The production database is unresponsive.", "user@test.com", Verified());

        // Act
        var ticket = await CreateProcessor().ProcessEmailAsync(email, CancellationToken.None);

        // Assert
        Assert.NotNull(ticket);
        Assert.NotEqual(Guid.Empty, ticket.Guid);
        Assert.Equal("URGENT: Database Down", ticket.Title);
        Assert.True(ticket.PriorityScore >= 4.0, "Expected strict urgency score");
        Assert.Contains("Sentiment-Critical", ticket.GerdaTags);

        // Verify Estimating was called
        _mockEstimatingService.Verify(x => x.EstimateComplexityAsync(ticket.Guid), Times.Once);

        // Verify Lifecycle Create was called with the sender's own customer id —
        // not the literal "system-email" that no customer has (T-05).
        _mockTicketLifecycle.Verify(x => x.ExecuteAsync(
            It.Is<CreateTicketCommand>(c => c.Description == email.Body && c.CustomerId == sender.Id),
            It.Is<TicketContext>(ctx => ctx.UserId == sender.Id)), Times.Once);

        // Verify direct repository update and commit for post-creation field changes
        _mockTicketRepository.Verify(x => x.UpdateAsync(It.Is<Ticket>(t => t.Guid == ticket.Guid)), Times.Once);
        _mockUnitOfWork.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessEmailAsync_HandlesNeutralEmail()
    {
        // Arrange
        SeedSender("user@test.com");
        var mockTicket = new Ticket { Guid = Guid.NewGuid(), Title = "Question about features", GerdaTags = "" };
        _mockTicketLifecycle.Setup(x => x.ExecuteAsync(
                It.IsAny<CreateTicketCommand>(),
                It.IsAny<TicketContext>()))
            .ReturnsAsync(new TicketResult { Success = true, Ticket = mockTicket });

        _mockSentimentAnalyzer.Setup(a => a.Analyze(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((1.0, "Normal"));

        var email = new EmailContent("Question about features", "Can you tell me more?", "user@test.com", Verified());

        // Act
        var ticket = await CreateProcessor().ProcessEmailAsync(email, CancellationToken.None);

        // Assert
        Assert.Equal(1.0, ticket.PriorityScore);
        Assert.Contains("Sentiment-Normal", ticket.GerdaTags);

        _mockTicketRepository.Verify(x => x.UpdateAsync(It.IsAny<Ticket>()), Times.Once);
        _mockUnitOfWork.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessEmailAsync_RefusesAMessageWhoseSenderWasNotVerified()
    {
        var email = new EmailContent(
            "Invoice attached",
            "Pay this",
            "chef@mairie.example",
            SenderVerdict.Refuse("unauthenticated:spf=none dkim=none dmarc=none header.from=absent"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateProcessor().ProcessEmailAsync(email, CancellationToken.None));

        _mockTicketLifecycle.Verify(x => x.ExecuteAsync(
            It.IsAny<CreateTicketCommand>(), It.IsAny<TicketContext>()), Times.Never);
    }

    [Fact]
    public async Task ProcessEmailAsync_CreatesTheCustomerOnFirstContact()
    {
        // Arrange
        _mockUserRepository.Setup(x => x.GetUserByEmailAsync("nouveau@citoyen.be"))
            .ReturnsAsync((ApplicationUser?)null);

        ApplicationUser? created = null;
        string? capturedPassword = null;
        _mockUserRepository
            .Setup(x => x.CreateCustomerAsync(It.IsAny<ApplicationUser>(), It.IsAny<string>()))
            .Callback<ApplicationUser, string>((user, password) =>
            {
                created = user;
                capturedPassword = password;
            })
            .ReturnsAsync(true);

        var mockTicket = new Ticket { Guid = Guid.NewGuid(), Title = "Hello", GerdaTags = "" };
        _mockTicketLifecycle.Setup(x => x.ExecuteAsync(
                It.IsAny<CreateTicketCommand>(), It.IsAny<TicketContext>()))
            .ReturnsAsync(new TicketResult { Success = true, Ticket = mockTicket });
        _mockSentimentAnalyzer.Setup(a => a.Analyze(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((1.0, "Normal"));

        var email = new EmailContent(
            "Hello", "Where is my bin?", "nouveau@citoyen.be",
            new SenderVerdict(true, true, "dmarc", "dmarc=pass header.from=citoyen.be"));

        // Act
        await CreateProcessor().ProcessEmailAsync(email, CancellationToken.None);

        // Assert: the account is created for that address, with a password nobody
        // knows — mail alone must not be enough to sign in as somebody.
        _mockUserRepository.Verify(x => x.CreateCustomerAsync(
            It.Is<ApplicationUser>(u => u.Email == "nouveau@citoyen.be" && u.UserName == "nouveau@citoyen.be"),
            It.Is<string>(p => p.Length >= 16)), Times.Once);
        Assert.NotNull(capturedPassword);
        Assert.NotNull(created);
        Assert.False(string.IsNullOrWhiteSpace(created!.Id));

        // And the ticket is filed under the created account, not the literal id.
        _mockTicketLifecycle.Verify(x => x.ExecuteAsync(
            It.Is<CreateTicketCommand>(c => c.CustomerId == created.Id && c.CustomerId != "system-email"),
            It.IsAny<TicketContext>()), Times.Once);
    }
}
