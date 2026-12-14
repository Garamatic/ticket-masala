using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// T-31 / VULN-61: the staff cookie carried <c>SameSite=Lax</c> justified by the
/// mailed magic link — a link that issues the portal cookie, not this one, and
/// nothing signs staff in cross-site. The setting is read from the options the
/// application registered, not from the source text, because a value in the file
/// that nothing binds is the defect this review keeps finding.
/// </summary>
public class SameSiteWiringTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public SameSiteWiringTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    private CookieAuthenticationOptions ApplicationCookieOptions()
        => _factory.Services
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme);

    [Fact]
    public void StaffCookie_IsSameSiteStrict()
    {
        Assert.Equal(SameSiteMode.Strict, ApplicationCookieOptions().Cookie.SameSite);
    }

    [Fact]
    public void StaffCookie_IsHttpOnly()
    {
        Assert.True(ApplicationCookieOptions().Cookie.HttpOnly);
    }
}
