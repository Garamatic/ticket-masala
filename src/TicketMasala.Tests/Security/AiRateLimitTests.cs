using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TicketMasala.Domain.Data;
using TicketMasala.Domain.Entities;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// AI-07: the AI generation endpoints must be rate limited.
///
/// Every click on "Generate summary" or "Generate roadmap" is a model call that
/// costs money, and until this test existed nothing bounded how many a staff user
/// could trigger. The assertion is on the transport: the eleventh call inside the
/// window is refused with 429, and the earlier ones are not.
///
/// The action itself is not exercised — the endpoint middleware answers before the
/// controller runs — so this needs no model and no seeded ticket.
/// </summary>
public class AiRateLimitTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public AiRateLimitTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    private HttpClient CreateStaffClient()
    {
        return _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            // `appsettings.Testing.json` raises the login and general budgets so the
            // rest of the suite does not drain a bucket meant for people. It
            // deliberately leaves the AI budget alone: this test asserts the shipped
            // default, which is the number the demo and production run with.
            builder.ConfigureTestServices(services =>
            {
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "Test";
                    options.DefaultChallengeScheme = "Test";
                })
                .AddScheme<StaffAuthOptions, StaffAuthHandler>("Test", _ => { });

                var sp = services.BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = false,
                    ValidateOnBuild = false
                });
                using var scope = sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MasalaDbContext>();
                if (!db.Users.Any(u => u.Id == "ai-rate-test-employee"))
                {
                    db.Users.Add(new ApplicationUser
                    {
                        Id = "ai-rate-test-employee",
                        UserName = "ai.rate.test",
                        Email = "ai.rate.test@example.com",
                        FirstName = "AI",
                        LastName = "Tester",
                        PhoneNumber = "555-0199",
                        Phone = "555-0199"
                    });
                    db.SaveChanges();
                }
            });
        }).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [Fact]
    public async Task AiSummary_IsRefusedAfterTheWindowBudgetIsSpent()
    {
        var client = CreateStaffClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Test");

        var statuses = new List<HttpStatusCode>();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var response = await client.PostAsync(
                $"/Ticket/GenerateAiSummary?ticketId={Guid.NewGuid()}", content: null);
            statuses.Add(response.StatusCode);
        }

        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses.Take(10));
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses.Skip(10));
    }
}

public class StaffAuthOptions : AuthenticationSchemeOptions
{
}

public class StaffAuthHandler : AuthenticationHandler<StaffAuthOptions>
{
    public StaffAuthHandler(
        IOptionsMonitor<StaffAuthOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.Name, "AI Rate Tester"),
            new Claim(ClaimTypes.NameIdentifier, "ai-rate-test-employee"),
            new Claim(ClaimTypes.Role, "Employee"),
        };
        var identity = new ClaimsIdentity(claims, "Identity.Application");
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), "Test");

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
