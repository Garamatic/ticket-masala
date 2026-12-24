using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TicketMasala.Domain.Data;
using TicketMasala.Tests.IntegrationTests;
using Xunit;
using PageHelpers = TicketMasala.Tests.IntegrationTests.TestHelpers;

namespace TicketMasala.Tests.Security;

/// <summary>
/// VULN-16: an address nobody confirmed must not become a signed-in account.
///
/// The option was on, and the register page tested a different one, so a stranger was
/// signed in straight after posting the form. These drive the form itself.
/// </summary>
public class SelfRegistrationTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string SessionCookie = ".AspNetCore.Identity.Application";
    private readonly CustomWebApplicationFactory _factory;

    public SelfRegistrationTests(CustomWebApplicationFactory factory) => _factory = factory;

    private HttpClient Client(string? enabled) =>
        _factory.WithWebHostBuilder(b =>
        {
            if (enabled != null)
                b.UseSetting("Registration:Enabled", enabled);
        }).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static FormUrlEncodedContent Form(string email, string? token) => new(new Dictionary<string, string>
    {
        ["Input.FirstName"] = "Eve",
        ["Input.LastName"] = "Example",
        ["Input.Phone"] = "0470000000",
        ["Input.Email"] = email,
        ["Input.Password"] = "Str0ng!Passw0rd",
        ["Input.ConfirmPassword"] = "Str0ng!Passw0rd",
        ["__RequestVerificationToken"] = token ?? string.Empty
    });

    private bool AccountExists(string email)
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<MasalaDbContext>().Users.Any(u => u.Email == email);
    }

    [Fact]
    public async Task Registration_is_off_unless_it_is_switched_on()
    {
        using var client = Client(enabled: null);
        var email = $"{Guid.NewGuid():N}@example.test";
        var login = await (await client.GetAsync("/Identity/Account/Login")).Content.ReadAsStringAsync();
        var token = PageHelpers.ExtractAntiforgeryToken(login);
        Assert.False(string.IsNullOrEmpty(token));

        var get = await client.GetAsync("/Identity/Account/Register");
        var post = await client.PostAsync("/Identity/Account/Register", Form(email, token));
        var confirmation = await client.GetAsync($"/Identity/Account/RegisterConfirmation?email={email}");

        Assert.False(AccountExists(email));
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, confirmation.StatusCode);
        Assert.DoesNotContain("Account/Register", login);
    }

    [Fact]
    public async Task When_on_a_new_account_is_not_signed_in_and_the_link_is_not_shown()
    {
        using var client = Client(enabled: "true");
        var email = $"{Guid.NewGuid():N}@example.test";
        var page = await (await client.GetAsync("/Identity/Account/Register")).Content.ReadAsStringAsync();

        var post = await client.PostAsync("/Identity/Account/Register",
            Form(email, PageHelpers.ExtractAntiforgeryToken(page)));
        var confirmation = await client.GetAsync($"/Identity/Account/RegisterConfirmation?email={email}");
        var unknown = await client.GetAsync("/Identity/Account/RegisterConfirmation?email=nobody@example.test");

        Assert.True(AccountExists(email));
        Assert.DoesNotContain(
            post.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [],
            c => c.StartsWith(SessionCookie, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        Assert.DoesNotContain("ConfirmEmail", await confirmation.Content.ReadAsStringAsync());
        // The same answer either way, so the page does not say which addresses exist.
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
    }
}
