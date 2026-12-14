using System.Security.Cryptography;
using System.Text;

namespace TicketMasala.Web.Security;

/// <summary>
/// The identity a delegated agent call is made *for*.
/// </summary>
/// <param name="SubjectId">The staff member's Identity id.</param>
/// <param name="Roles">The roles the staff member held when the token was minted.</param>
public sealed record AgentSubject(string SubjectId, IReadOnlyList<string> Roles);

public interface IAgentDelegationService
{
    /// <summary>The header the agent echoes back on every tool call.</summary>
    public const string HeaderName = "X-Agent-Delegation";

    /// <summary>True when a signing key is configured, i.e. delegation can work.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Mints a token binding the caller's subject and roles to an expiry.
    /// </summary>
    /// <exception cref="InvalidOperationException">No signing key is configured.</exception>
    string CreateToken(string subjectId, IEnumerable<string> roles, TimeSpan lifetime);

    /// <summary>Validates a token and yields the subject it was issued for.</summary>
    bool TryValidate(string? token, out AgentSubject subject);
}

/// <summary>
/// Identifies *who* an agent tool call is made for (AI-03).
///
/// The shared <c>Agentic:ApiKey</c> proves one thing only: the caller is the
/// agentic service. It used to be the whole story, and the handler answered every
/// valid key with a fixed principal named <c>system</c> holding role
/// <c>System</c> — so one credential read and wrote every citizen's tickets, and
/// nothing in the audit trail said who asked. That is a confused deputy: the
/// agent was trusted to speak for everybody because it was trusted to speak at
/// all.
///
/// So the staff session that starts a chat now mints a short-lived token naming
/// the member it is acting for, and the agent echoes it back on each tool call.
/// The handler reads the subject out of this token instead of inventing one.
///
/// Construction mirrors <see cref="PortalSessionService"/> deliberately: HMAC
/// SHA-256 over a compact ``kind|subject|roles|expiry`` payload, nothing stored
/// server-side, a distinct signing key, and the kind inside the signed payload so
/// a portal login token can never be replayed as a delegation token.
/// </summary>
public sealed class AgentDelegationService : IAgentDelegationService
{
    public const string Kind = "agent";

    private const string Version = "v1";
    private const int KeyBytes = 32;
    private const int MaxSubjectLength = 200;
    private const int MaxRoleLength = 64;
    private const int MaxRoles = 8;

    private readonly byte[]? _key;
    private readonly ILogger<AgentDelegationService> _logger;

    public AgentDelegationService(IConfiguration configuration, ILogger<AgentDelegationService> logger)
    {
        _logger = logger;

        var configured = configuration["Agentic:DelegationKey"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            // Fail closed and loudly. The API-key scheme refuses every request
            // while this is unset, so the failure is visible at the first tool
            // call rather than silently widening to "any key holder is everyone".
            _logger.LogError(
                "Agentic:DelegationKey is not configured; agent tool calls are refused. " +
                "Set Agentic__DelegationKey (see demo/docs/ADMIN-PASSWORDS.md).");
            _key = null;
            return;
        }

        _key = TryParseHex(configured, out var raw) && raw.Length == KeyBytes
            ? raw
            : SHA256.HashData(Encoding.UTF8.GetBytes(configured));
    }

    public bool IsConfigured => _key is not null;

    public string CreateToken(string subjectId, IEnumerable<string> roles, TimeSpan lifetime)
    {
        if (_key is null)
        {
            throw new InvalidOperationException("Agentic:DelegationKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(subjectId) || subjectId.Length > MaxSubjectLength)
        {
            throw new ArgumentException("A subject id is required.", nameof(subjectId));
        }

        // Roles travel inside the signed payload, so a caller cannot add one. An
        // empty set is legitimate (an authenticated user with no role still has
        // an identity), but it must not smuggle a separator.
        var normalisedRoles = roles
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Where(r => r.Length <= MaxRoleLength && r.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxRoles)
            .ToList();

        var expiry = DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds();
        var payload = $"{Kind}|{subjectId}|{string.Join(',', normalisedRoles)}|{expiry}";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var signature = HMACSHA256.HashData(_key, payloadBytes);

        return $"{Version}.{Base64Url(payloadBytes)}.{Base64Url(signature)}";
    }

    public bool TryValidate(string? token, out AgentSubject subject)
    {
        subject = new AgentSubject(string.Empty, Array.Empty<string>());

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
        if (payload.Length != 4 || !string.Equals(payload[0], Kind, StringComparison.Ordinal))
        {
            // Four fields, and the kind is checked inside the signature: a portal
            // login token (three fields, kind "login") cannot be reused here.
            return false;
        }

        if (string.IsNullOrWhiteSpace(payload[1]) || payload[1].Length > MaxSubjectLength)
        {
            return false;
        }

        if (!long.TryParse(payload[3], out var expiry))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= expiry)
        {
            return false;
        }

        var roles = payload[2].Length == 0
            ? Array.Empty<string>()
            : payload[2].Split(',', StringSplitOptions.RemoveEmptyEntries);

        subject = new AgentSubject(payload[1], roles);
        return true;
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
