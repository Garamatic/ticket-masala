using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TicketMasala.Web.Security;

namespace TicketMasala.Tests.Security;

/// <summary>
/// Tests for the portal session tokens (VULN-04).
///
/// The properties asserted here are the ones the finding turned on: identity is
/// carried in a value the server signed, not one the caller chose; expiry is
/// enforced; a login token cannot be replayed as a session; and a tampered token
/// is rejected. Nothing is stored server-side, so the signature is the whole
/// security argument and it gets tested accordingly.
/// </summary>
public class PortalSessionServiceTests
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static PortalSessionService CreateService(string? key = Key)
    {
        var settings = new Dictionary<string, string?>();
        if (key is not null)
        {
            settings["Portal:SessionKey"] = key;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new PortalSessionService(configuration, NullLogger<PortalSessionService>.Instance);
    }

    [Fact]
    public void Round_trips_a_login_token()
    {
        var service = CreateService();

        var token = service.CreateLoginToken("Jean.Dupont@Citoyen.be", TimeSpan.FromMinutes(15));

        Assert.True(service.TryValidateLoginToken(token, out var email));
        Assert.Equal("jean.dupont@citoyen.be", email);
    }

    [Fact]
    public void Round_trips_a_session_token()
    {
        var service = CreateService();

        var token = service.CreateSessionToken("jean.dupont@citoyen.be", TimeSpan.FromHours(2));

        Assert.True(service.TryValidateSessionToken(token, out var email));
        Assert.Equal("jean.dupont@citoyen.be", email);
    }

    [Fact]
    public void A_login_token_is_not_a_session_token()
    {
        var service = CreateService();
        var login = service.CreateLoginToken("jean.dupont@citoyen.be", TimeSpan.FromMinutes(15));

        Assert.False(service.TryValidateSessionToken(login, out _));
    }

    [Fact]
    public void A_session_token_is_not_a_login_token()
    {
        var service = CreateService();
        var session = service.CreateSessionToken("jean.dupont@citoyen.be", TimeSpan.FromHours(2));

        Assert.False(service.TryValidateLoginToken(session, out _));
    }

    [Fact]
    public void Rejects_an_expired_token()
    {
        var service = CreateService();
        var token = service.CreateLoginToken("jean.dupont@citoyen.be", TimeSpan.FromSeconds(-1));

        Assert.False(service.TryValidateLoginToken(token, out _));
    }

    [Fact]
    public void Rejects_a_tampered_payload()
    {
        var service = CreateService();
        var token = service.CreateLoginToken("jean.dupont@citoyen.be", TimeSpan.FromMinutes(15));

        // Swap the address for someone else's while keeping the signature.
        var parts = token.Split('.');
        var payload = System.Text.Encoding.UTF8.GetString(FromBase64Url(parts[1]))
            .Replace("jean.dupont@citoyen.be", "autre.citoyen@citoyen.be");
        var forged = $"{parts[0]}.{ToBase64Url(System.Text.Encoding.UTF8.GetBytes(payload))}.{parts[2]}";

        Assert.False(service.TryValidateLoginToken(forged, out _));
    }

    [Fact]
    public void Rejects_a_signature_from_another_key()
    {
        var token = CreateService().CreateLoginToken("jean.dupont@citoyen.be", TimeSpan.FromMinutes(15));
        var otherService = CreateService(new string('f', 64));

        Assert.False(otherService.TryValidateLoginToken(token, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("v1.only-two-parts")]
    [InlineData("v2.abc.def")]
    public void Rejects_malformed_tokens(string? token)
    {
        var service = CreateService();

        Assert.False(service.TryValidateLoginToken(token, out _));
    }

    [Fact]
    public void Is_not_configured_without_a_key_and_refuses_to_sign()
    {
        var service = CreateService(key: null);

        Assert.False(service.IsConfigured);
        Assert.Throws<InvalidOperationException>(
            () => service.CreateLoginToken("jean.dupont@citoyen.be", TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void Fails_closed_for_an_empty_key()
    {
        var service = CreateService(key: "   ");

        Assert.False(service.IsConfigured);
        Assert.False(service.TryValidateLoginToken("v1.abc.def", out _));
    }

    [Fact]
    public void Accepts_a_short_passphrase_by_deriving_the_key()
    {
        // Derivation keeps one unpredictable configuration value sufficient, and
        // never falls back to a default.
        var service = CreateService(key: "a passphrase, not hex");

        var token = service.CreateSessionToken("jean.dupont@citoyen.be", TimeSpan.FromMinutes(5));

        Assert.True(service.TryValidateSessionToken(token, out var email));
        Assert.Equal("jean.dupont@citoyen.be", email);
    }

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
