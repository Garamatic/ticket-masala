using System.Security.Cryptography;
using System.Text;

namespace TicketMasala.Web.Security;

/// <summary>
/// Issues and validates the two tokens the citizen portal needs:
///
/// * a short-lived, single-purpose **login token** that is mailed to the address
///   the citizen typed, proving control of that mailbox;
/// * a **session token** stored in an HttpOnly cookie, so the browser never holds
///   an identity it can choose.
///
/// Both are HMAC-SHA256 over a compact payload. Nothing is stored server-side:
/// the signature is the proof, the expiry bounds the damage, and the `kind` field
/// stops a login token being replayed as a session (or the reverse).
///
/// Deliberately no database table: a token store is the right answer for true
/// single-use semantics, but it needs a migration this project cannot ship
/// unexercised. The trade-off is documented in the report (§5.5).
/// </summary>
public interface IPortalSessionService
{
    /// <summary>Creates a login token for <paramref name="email"/>.</summary>
    /// <exception cref="InvalidOperationException">No signing key is configured.</exception>
    string CreateLoginToken(string email, TimeSpan lifetime);

    /// <summary>Creates a session token for <paramref name="email"/>.</summary>
    /// <exception cref="InvalidOperationException">No signing key is configured.</exception>
    string CreateSessionToken(string email, TimeSpan lifetime);

    /// <summary>Validates a login token and yields the address it was issued to.</summary>
    bool TryValidateLoginToken(string? token, out string email);

    /// <summary>Validates a session token and yields the address it was issued to.</summary>
    bool TryValidateSessionToken(string? token, out string email);

    /// <summary>True when a signing key is configured, i.e. the feature can work.</summary>
    bool IsConfigured { get; }
}

public sealed class PortalSessionService : IPortalSessionService
{
    public const string LoginKind = "login";
    public const string SessionKind = "session";

    private const string Version = "v1";
    private const int KeyBytes = 32;

    private readonly byte[]? _key;
    private readonly ILogger<PortalSessionService> _logger;

    public PortalSessionService(IConfiguration configuration, ILogger<PortalSessionService> logger)
    {
        _logger = logger;

        var configured = configuration["Portal:SessionKey"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            _logger.LogError(
                "Portal:SessionKey is not configured; portal login is disabled. " +
                "Set Portal__SessionKey (see demo/docs/ADMIN-PASSWORDS.md).");
            _key = null;
            return;
        }

        // Accept a hex-encoded 32-byte key, otherwise derive 32 bytes from the
        // configured passphrase. Deriving is not ideal for a real secret store,
        // but it keeps one unpredictable value sufficient and never a default.
        _key = TryParseHex(configured, out var raw) && raw.Length == KeyBytes
            ? raw
            : SHA256.HashData(Encoding.UTF8.GetBytes(configured));
    }

    public bool IsConfigured => _key is not null;

    public string CreateLoginToken(string email, TimeSpan lifetime) =>
        CreateToken(LoginKind, email, lifetime);

    public string CreateSessionToken(string email, TimeSpan lifetime) =>
        CreateToken(SessionKind, email, lifetime);

    public bool TryValidateLoginToken(string? token, out string email) =>
        TryValidate(LoginKind, token, out email);

    public bool TryValidateSessionToken(string? token, out string email) =>
        TryValidate(SessionKind, token, out email);

    private string CreateToken(string kind, string email, TimeSpan lifetime)
    {
        if (_key is null)
        {
            throw new InvalidOperationException("Portal:SessionKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            throw new ArgumentException("An email address is required.", nameof(email));
        }

        var payload = $"{kind}|{email.Trim().ToLowerInvariant()}|{DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds()}";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var signature = HMACSHA256.HashData(_key, payloadBytes);

        return $"{Version}.{Base64Url(payloadBytes)}.{Base64Url(signature)}";
    }

    private bool TryValidate(string expectedKind, string? token, out string email)
    {
        email = string.Empty;

        if (_key is null || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var parts = token.Split('.');
        if (parts.Length != 3 || parts[0] != Version)
        {
            return false;
        }

        byte[] payloadBytes;
        byte[] presentedSignature;
        try
        {
            payloadBytes = FromBase64Url(parts[1]);
            presentedSignature = FromBase64Url(parts[2]);
        }
        catch (FormatException)
        {
            return false;
        }

        var expectedSignature = HMACSHA256.HashData(_key, payloadBytes);
        if (presentedSignature.Length != expectedSignature.Length ||
            !CryptographicOperations.FixedTimeEquals(presentedSignature, expectedSignature))
        {
            return false;
        }

        var payload = Encoding.UTF8.GetString(payloadBytes).Split('|');
        if (payload.Length != 3)
        {
            return false;
        }

        if (!string.Equals(payload[0], expectedKind, StringComparison.Ordinal))
        {
            // A login token is not a session token, and vice versa.
            return false;
        }

        if (!long.TryParse(payload[2], out var expiry))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= expiry)
        {
            return false;
        }

        email = payload[1];
        return !string.IsNullOrWhiteSpace(email);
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

    private static bool TryParseHex(string value, out byte[] bytes)
    {
        bytes = [];
        if (value.Length % 2 != 0)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
