using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TicketMasala.Web.Security;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// Tests for agent delegation (AI-03 / T-03).
///
/// The property the finding turned on: a tool call reaches ticket-masala as the
/// staff member who asked for it, and the shared API key alone is not an identity.
/// So these tests assert that the subject and roles survive the round trip, that a
/// token cannot be extended, altered or re-signed, that a portal token is not an
/// agent token, and that the API-key handler refuses a key with no delegation
/// instead of falling back to a system principal.
/// </summary>
public class AgentDelegationTests
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ApiKey = "agent-shared-key";
    private const string StaffId = "6f1c2f0a-7d3b-4c8e-9a11-2b3c4d5e6f70";

    private static AgentDelegationService CreateService(string? key = Key)
    {
        var settings = new Dictionary<string, string?>();
        if (key is not null)
        {
            settings["Agentic:DelegationKey"] = key;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new AgentDelegationService(configuration, NullLogger<AgentDelegationService>.Instance);
    }

    [Fact]
    public void Round_trips_the_subject_and_roles()
    {
        var service = CreateService();

        var token = service.CreateToken(StaffId, ["Employee", "Admin"], TimeSpan.FromMinutes(15));

        Assert.True(service.TryValidate(token, out var subject));
        Assert.Equal(StaffId, subject.SubjectId);
        Assert.Equal(new[] { "Admin", "Employee" }, subject.Roles.OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public void Round_trips_a_subject_with_no_roles()
    {
        var service = CreateService();

        var token = service.CreateToken(StaffId, [], TimeSpan.FromMinutes(15));

        Assert.True(service.TryValidate(token, out var subject));
        Assert.Equal(StaffId, subject.SubjectId);
        Assert.Empty(subject.Roles);
    }

    [Fact]
    public void Rejects_an_expired_token()
    {
        var service = CreateService();

        var token = service.CreateToken(StaffId, ["Employee"], TimeSpan.FromMinutes(-1));

        Assert.False(service.TryValidate(token, out _));
    }

    [Fact]
    public void Rejects_a_token_signed_with_another_key()
    {
        var minted = CreateService().CreateToken(StaffId, ["Admin"], TimeSpan.FromMinutes(15));
        var other = CreateService("ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");

        Assert.False(other.TryValidate(minted, out _));
    }

    [Fact]
    public void Rejects_an_altered_subject()
    {
        var service = CreateService();
        var token = service.CreateToken(StaffId, ["Employee"], TimeSpan.FromMinutes(15));

        // Re-encode the payload with a different subject, keeping the signature.
        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(FromBase64Url(parts[1]));
        var tamperedPayload = payload.Replace(StaffId, "attacker-chosen-id");
        var tampered = $"{parts[0]}.{Base64Url(Encoding.UTF8.GetBytes(tamperedPayload))}.{parts[2]}";

        Assert.False(service.TryValidate(tampered, out _));
    }

    [Fact]
    public void Rejects_an_altered_role()
    {
        var service = CreateService();
        var token = service.CreateToken(StaffId, ["Employee"], TimeSpan.FromMinutes(15));

        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(FromBase64Url(parts[1]));
        var tamperedPayload = payload.Replace("|Employee|", "|Admin|");
        var tampered = $"{parts[0]}.{Base64Url(Encoding.UTF8.GetBytes(tamperedPayload))}.{parts[2]}";

        Assert.False(service.TryValidate(tampered, out _));
    }

    [Fact]
    public void Rejects_a_portal_token_signed_with_the_same_key()
    {
        var service = CreateService();

        // Same key, same construction, different purpose: the kind lives inside the
        // signature, so a citizen's login token cannot become a staff identity.
        var expiry = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds();
        var payload = Encoding.UTF8.GetBytes($"login|someone@example.com|{expiry}");
        var signed = Sign(payload);

        Assert.False(service.TryValidate(signed, out _));
    }

    [Fact]
    public void Rejects_garbage()
    {
        var service = CreateService();

        Assert.False(service.TryValidate(null, out _));
        Assert.False(service.TryValidate(string.Empty, out _));
        Assert.False(service.TryValidate("not-a-token", out _));
        Assert.False(service.TryValidate("v2.abc.def", out _));
        Assert.False(service.TryValidate("v1.!!!!.!!!!", out _));
    }

    [Fact]
    public void Without_a_key_it_refuses_to_mint_and_accepts_nothing()
    {
        var service = CreateService(key: null);

        Assert.False(service.IsConfigured);
        Assert.Throws<InvalidOperationException>(() =>
            service.CreateToken(StaffId, ["Employee"], TimeSpan.FromMinutes(15)));
        Assert.False(service.TryValidate("v1.abc.def", out _));
    }

    [Fact]
    public async Task Api_key_alone_is_a_service_principal_not_a_user()
    {
        var handler = CreateHandler(CreateService());
        var context = Context(("Authorization", $"Bearer {ApiKey}"));

        await handler.InitializeAsync(Scheme(), context);
        var result = await handler.AuthenticateAsync();

        // Background work still has to read a ticket to compose a notification,
        // but it is not a person: no staff role, no user id, nothing to inherit.
        Assert.True(result.Succeeded);
        var principal = result.Principal!;
        Assert.Equal("agentic-service", principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.True(principal.IsInRole(ApiKeyAuthenticationHandler.ServiceRole));
        Assert.False(principal.IsInRole("Admin"));
        Assert.False(principal.IsInRole("Employee"));
        Assert.False(principal.IsInRole("System"));
    }

    [Fact]
    public async Task Api_key_with_a_delegation_token_becomes_that_staff_member()
    {
        var delegation = CreateService();
        var token = delegation.CreateToken(StaffId, ["Employee"], TimeSpan.FromMinutes(15));
        var handler = CreateHandler(delegation);
        var context = Context(
            ("Authorization", $"Bearer {ApiKey}"),
            (IAgentDelegationService.HeaderName, token));

        await handler.InitializeAsync(Scheme(), context);
        var result = await handler.AuthenticateAsync();

        Assert.True(result.Succeeded);
        var principal = result.Principal!;
        Assert.Equal(StaffId, principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.True(principal.IsInRole("Employee"));
        Assert.False(principal.IsInRole("System"));
    }

    [Fact]
    public async Task A_forged_delegation_token_is_refused()
    {
        var handler = CreateHandler(CreateService());
        var context = Context(
            ("Authorization", $"Bearer {ApiKey}"),
            (IAgentDelegationService.HeaderName, "v1.Zm9yZ2Vk.c2lnbmF0dXJl"));

        await handler.InitializeAsync(Scheme(), context);
        var result = await handler.AuthenticateAsync();

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task A_wrong_api_key_is_refused_even_with_a_valid_token()
    {
        var delegation = CreateService();
        var token = delegation.CreateToken(StaffId, ["Employee"], TimeSpan.FromMinutes(15));
        var handler = CreateHandler(delegation);
        var context = Context(
            ("Authorization", "Bearer wrong-key"),
            (IAgentDelegationService.HeaderName, token));

        await handler.InitializeAsync(Scheme(), context);
        var result = await handler.AuthenticateAsync();

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Two_delegation_headers_are_refused()
    {
        var delegation = CreateService();
        var token = delegation.CreateToken(StaffId, ["Employee"], TimeSpan.FromMinutes(15));
        var handler = CreateHandler(delegation);
        var context = Context(("Authorization", $"Bearer {ApiKey}"));
        context.Request.Headers[IAgentDelegationService.HeaderName] = new StringValues(new[] { token, token });

        await handler.InitializeAsync(Scheme(), context);
        var result = await handler.AuthenticateAsync();

        Assert.False(result.Succeeded);
    }

    private static ApiKeyAuthenticationHandler CreateHandler(IAgentDelegationService delegation)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Agentic:ApiKey"] = ApiKey })
            .Build();

        return new ApiKeyAuthenticationHandler(
            new StaticOptionsMonitor(new ApiKeyAuthenticationSchemeOptions()),
            NullLoggerFactory.Instance,
            System.Text.Encodings.Web.UrlEncoder.Default,
            configuration,
            delegation);
    }

    private static AuthenticationScheme Scheme() =>
        new("ApiKey", displayName: null, typeof(ApiKeyAuthenticationHandler));

    private static DefaultHttpContext Context(params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }

    private static string Sign(byte[] payloadBytes)
    {
        var keyBytes = Convert.FromHexString(Key);
        var signature = HMACSHA256.HashData(keyBytes, payloadBytes);
        return $"v1.{Base64Url(payloadBytes)}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = (padded.Length % 4) switch
        {
            2 => padded + "==",
            3 => padded + "=",
            0 => padded,
            _ => throw new FormatException("Invalid base64url length."),
        };

        return Convert.FromBase64String(padded);
    }

    private sealed class StaticOptionsMonitor(ApiKeyAuthenticationSchemeOptions value)
        : IOptionsMonitor<ApiKeyAuthenticationSchemeOptions>
    {
        public ApiKeyAuthenticationSchemeOptions CurrentValue => value;

        public ApiKeyAuthenticationSchemeOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<ApiKeyAuthenticationSchemeOptions, string?> listener) => null;
    }
}
