using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TicketMasala.Web.Security;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// T-31 / VULN-60: the cap is only real if it is attached to the application
/// cookie scheme. These tests read the events the application actually
/// registered — the decision function has its own suite, and a correct pure
/// function wired to nothing would still leave sessions unbounded.
/// </summary>
public class AbsoluteSessionWiringTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public AbsoluteSessionWiringTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    private CookieAuthenticationOptions ApplicationCookieOptions()
    {
        var monitor = _factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        return monitor.Get(IdentityConstants.ApplicationScheme);
    }

    private sealed class RecordingAuthenticationService : IAuthenticationService
    {
        public List<string> SignedOut { get; } = new();

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
            => Task.FromResult(AuthenticateResult.NoResult());

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
            => Task.CompletedTask;

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            SignedOut.Add(scheme ?? string.Empty);
            return Task.CompletedTask;
        }
    }

    private static (DefaultHttpContext Http, RecordingAuthenticationService Auth) ContextWithServices()
    {
        var auth = new RecordingAuthenticationService();
        var services = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(auth)
            .BuildServiceProvider();

        var http = new DefaultHttpContext { RequestServices = services };
        return (http, auth);
    }

    private static ClaimsPrincipal StaffPrincipal()
        => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "gustave@desgoffe.gov") }, "test"));

    [Fact]
    public async Task SigningIn_StampsTheStartInstantIntoTheTicket()
    {
        var options = ApplicationCookieOptions();
        Assert.NotNull(options.Events.OnSigningIn);

        var (http, _) = ContextWithServices();
        var properties = new AuthenticationProperties();

        await options.Events.OnSigningIn(new CookieSigningInContext(
            http,
            new AuthenticationScheme(IdentityConstants.ApplicationScheme, null, typeof(CookieAuthenticationHandler)),
            options,
            StaffPrincipal(),
            properties,
            new CookieOptions()));

        Assert.True(properties.Items.TryGetValue(AbsoluteSessionPolicy.StartedAtItemKey, out var startedAt));
        Assert.False(AbsoluteSessionPolicy.HasExpired(
            startedAt, DateTimeOffset.UtcNow, AbsoluteSessionPolicy.DefaultLifetime));
    }

    [Fact]
    public async Task ValidatePrincipal_RejectsAndSignsOutAPastTheCapSession()
    {
        var options = ApplicationCookieOptions();
        Assert.NotNull(options.Events.OnValidatePrincipal);

        var (http, auth) = ContextWithServices();
        var properties = new AuthenticationProperties();
        properties.Items[AbsoluteSessionPolicy.StartedAtItemKey] =
            DateTimeOffset.UtcNow.Add(AbsoluteSessionPolicy.DefaultLifetime).Add(TimeSpan.FromMinutes(5))
                .ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        var ticket = new AuthenticationTicket(StaffPrincipal(), properties, IdentityConstants.ApplicationScheme);

        await options.Events.OnValidatePrincipal(new CookieValidatePrincipalContext(
            http,
            new AuthenticationScheme(IdentityConstants.ApplicationScheme, null, typeof(CookieAuthenticationHandler)),
            options,
            ticket));

        Assert.Contains(IdentityConstants.ApplicationScheme, auth.SignedOut);
    }

    [Fact]
    public async Task ValidatePrincipal_AcceptsASessionWithinTheCap()
    {
        var options = ApplicationCookieOptions();
        Assert.NotNull(options.Events.OnValidatePrincipal);

        var (http, auth) = ContextWithServices();
        var properties = new AuthenticationProperties();
        properties.Items[AbsoluteSessionPolicy.StartedAtItemKey] =
            DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        var ticket = new AuthenticationTicket(StaffPrincipal(), properties, IdentityConstants.ApplicationScheme);

        await options.Events.OnValidatePrincipal(new CookieValidatePrincipalContext(
            http,
            new AuthenticationScheme(IdentityConstants.ApplicationScheme, null, typeof(CookieAuthenticationHandler)),
            options,
            ticket));

        Assert.Empty(auth.SignedOut);
    }

    [Fact]
    public async Task ValidatePrincipal_RefusesATicketWithNoStamp()
    {
        var options = ApplicationCookieOptions();
        Assert.NotNull(options.Events.OnValidatePrincipal);

        var (http, auth) = ContextWithServices();
        var ticket = new AuthenticationTicket(
            StaffPrincipal(), new AuthenticationProperties(), IdentityConstants.ApplicationScheme);

        await options.Events.OnValidatePrincipal(new CookieValidatePrincipalContext(
            http,
            new AuthenticationScheme(IdentityConstants.ApplicationScheme, null, typeof(CookieAuthenticationHandler)),
            options,
            ticket));

        Assert.Contains(IdentityConstants.ApplicationScheme, auth.SignedOut);
    }
}
