using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using TicketMasala.Web.ViewModels.Api;
using Xunit;

namespace TicketMasala.Tests.Functional;

public class WorkContainersApiFunctionalTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public WorkContainersApiFunctionalTests(WebApplicationFactory<Program> factory, Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                var authServiceMock = new Mock<IAuthenticationService>();
                authServiceMock
                    .Setup(a => a.AuthenticateAsync(It.IsAny<HttpContext>(), It.IsAny<string>()))
                    .ReturnsAsync((HttpContext context, string scheme) =>
                    {
                        var claims = new[] {
                            new Claim(ClaimTypes.Name, "WorkContainer Tester"),
                            new Claim(ClaimTypes.NameIdentifier, "work-container-test-user-id"),
                            new Claim(ClaimTypes.Role, "Employee")
                        };
                        var identity = new ClaimsIdentity(claims, scheme);
                        var principal = new ClaimsPrincipal(identity);
                        var ticket = new AuthenticationTicket(principal, scheme);
                        return AuthenticateResult.Success(ticket);
                    });
                services.AddScoped(sp => authServiceMock.Object);

                // Ensure schema is created
                var sp = services.BuildServiceProvider();
                using (var scope = sp.CreateScope())
                {
                    var scopedServices = scope.ServiceProvider;
                    var db = scopedServices.GetRequiredService<TicketMasala.Domain.Data.MasalaDbContext>();
                    db.Database.EnsureCreated();

                    // Seed the project this suite asserts on, by name. The condition used to be
                    // "if the database is empty", which is why the seed silently did nothing when
                    // any other test had already written to the shared in-memory store: the suite
                    // still passed, because an empty list is a valid answer.
                    if (!db.Projects.Any(p => p.Name == "Seeded Project"))
                    {
                        db.Projects.Add(new TicketMasala.Domain.Entities.Project
                        {
                            Guid = Guid.NewGuid(),
                            Name = "Seeded Project",
                            Status = TicketMasala.Domain.Common.Status.InProgress,
                            CustomerIds = new List<string>() // Ensure new column is populated
                        });
                        db.SaveChanges();
                    }
                }
            });
        });
        try
        {
            _client = _factory.CreateClient();
            // Identity comes from the IAuthenticationService stub above, not from a request
            // header. This line used to set `Authorization: Test`, which no handler answers:
            // measured both ways (2x2, stub/header), the stub alone decides the outcome —
            // 200 with it, 401 without it, and the header changes nothing either way. It was
            // removed rather than left to imply an authentication that never happens.
        }
        catch (Exception ex)
        {
            _output.WriteLine($"Detailed Error Creating Client: {ex}");
            throw;
        }
        _output = output;
    }

    [Fact]
    public async Task Get_All_WorkContainers_Returns_Success_And_Json()
    {
        // Arrange
        // (Assumes fresh DB or seeded data, but even empty list is Success)

        // Act
        var response = await _client.GetAsync("/api/v1/work-containers");

        // Assert
        if (!response.IsSuccessStatusCode)
        {
            var contentStr = await response.Content.ReadAsStringAsync();
            _output.WriteLine($"Server Error Response: {contentStr}");
        }
        response.EnsureSuccessStatusCode(); // Status Code 200-299
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        Assert.NotNull(content);
        // Can try to deserialize to verify schema
        var containers = JsonSerializer.Deserialize<List<WorkContainerDto>>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(containers);
    }

    /// <summary>
    /// The seeding above runs through a second service provider built mid-configuration
    /// (<c>services.BuildServiceProvider()</c>), so it is only visible to the request pipeline because
    /// EF's internal provider is cached by its options and both providers therefore resolve the same
    /// <c>InMemoryDatabaseRoot</c>. That is a real dependency on EF internals, not an obvious one: if
    /// the provider or the database name ever changed on one side only, the fixture would seed an
    /// empty database and every test here would still pass, because an empty list is a valid answer.
    /// Measured when written: 1 project in the seeding provider, 1 in the request provider.
    /// </summary>
    [Fact]
    public async Task Seeded_Project_Is_Visible_Through_The_Api()
    {
        var response = await _client.GetAsync("/api/v1/work-containers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Seeded Project", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_NonExistent_WorkContainer_Returns_NotFound()
    {
        // Arrange
        var nonExistentId = Guid.NewGuid();

        // Act
        var response = await _client.GetAsync($"/api/v1/work-containers/{nonExistentId}");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Create_WorkContainer_Validates_Required_Fields()
    {
        // Arrange
        var invalidContainer = new WorkContainerDto(); // Missing Name, Status

        // Act
        var response = await _client.PostAsJsonAsync("/api/v1/work-containers", invalidContainer);

        // Assert
        // Expect 400 Bad Request due to [Required] attributes on DTO
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

/// <summary>
/// Regression test for VULN-31: /api/v1/work-containers served full CRUD with no
/// credentials in the demo deployment.
/// </summary>
/// <remarks>
/// This class deliberately registers **no** authentication mock. The sibling
/// suite above replaces <see cref="IAuthenticationService"/> with a stub that
/// answers every scheme successfully, and that stub makes authorization inert for
/// the whole host: <c>/Employee</c>, which has carried
/// <c>[Authorize(Roles = "Employee,Admin")]</c> for months, returns 200 to a
/// Customer principal there. A test that cannot fail proves nothing, so the
/// anonymous case is exercised against the real pipeline instead.
///
/// The environment is Development on purpose: that is where the hole existed,
/// because the global fallback policy used to be installed everywhere *except*
/// Development and Testing.
/// </remarks>
public class WorkContainersApiAnonymousAccessTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public WorkContainersApiAnonymousAccessTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.WithWebHostBuilder(b => b.UseEnvironment("Development")).CreateClient();
    }

    [Theory]
    [InlineData("/api/v1/work-containers")]
    [InlineData("/api/v1/work-containers/00000000-0000-0000-0000-000000000001")]
    public async Task Anonymous_Read_Is_Refused(string url)
    {
        var response = await _client.GetAsync(url);

        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Redirect
                or HttpStatusCode.Found or HttpStatusCode.Forbidden,
            $"anonymous GET {url} returned {(int)response.StatusCode}; it returned 200 before VULN-31 was fixed");
    }

    [Fact]
    public async Task Anonymous_Create_Is_Refused()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/work-containers", new WorkContainerDto
        {
            Name = "unauthorised",
            Status = "InProgress"
        });

        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Redirect
                or HttpStatusCode.Found or HttpStatusCode.Forbidden,
            $"anonymous POST returned {(int)response.StatusCode}; it returned 201 before VULN-31 was fixed");
    }
}
