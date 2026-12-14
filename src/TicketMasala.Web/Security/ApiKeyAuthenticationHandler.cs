using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TicketMasala.Web.Security;

public class ApiKeyAuthenticationSchemeOptions : AuthenticationSchemeOptions { }

/// <summary>
/// Authenticates the agentic service, and the staff member it is acting for.
///
/// The key alone used to be enough, and it produced a fixed principal named
/// <c>system</c> with role <c>System</c> — one shared identity for every tool
/// call, no matter which staff member (if any) had asked. Any key holder could
/// read or write every ticket and the audit trail recorded "system" as the actor
/// (AI-03 / T-03, confused deputy).
///
/// Now the key proves *the agent* is calling and a delegation token proves *who
/// for*. There are exactly two outcomes and neither is "be everyone":
///
/// * key + valid token — the principal is the staff member the token names, with
///   the roles captured when it was minted;
/// * key alone — a `Service` principal: the background event consumer composing a
///   notification, which is not a user and gets no user's access. It may read one
///   work item by id and nothing else (`WorkItemsController` restricts the rest to
///   staff), which is the whole capability that work needs.
///
/// A token that is present but invalid is refused outright rather than degraded to
/// `Service`: "your credential is broken" must never quietly widen what you can do.
/// </summary>
public class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyAuthenticationSchemeOptions>
{
    /// <summary>The role a key-only (background) caller holds.</summary>
    public const string ServiceRole = "Service";

    private readonly IConfiguration _configuration;
    private readonly IAgentDelegationService _delegation;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<ApiKeyAuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IConfiguration configuration,
        IAgentDelegationService delegation)
        : base(options, logger, encoder)
    {
        _configuration = configuration;
        _delegation = delegation;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var authHeaderValues))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var providedToken = authHeaderValues.ToString().Replace("Bearer ", "").Trim();
        var expectedKey = _configuration["Agentic:ApiKey"];

        if (string.IsNullOrEmpty(expectedKey) || !FixedTimeEquals(expectedKey, providedToken))
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid API Key."));
        }

        if (!Request.Headers.TryGetValue(IAgentDelegationService.HeaderName, out var delegationValues) ||
            delegationValues.Count == 0)
        {
            return Task.FromResult(AuthenticateResult.Success(ServiceTicket()));
        }

        // Exactly one delegation header. Several would let two parsers disagree
        // about who the call is for.
        if (delegationValues.Count != 1)
        {
            return Task.FromResult(AuthenticateResult.Fail(
                $"{IAgentDelegationService.HeaderName} must appear exactly once."));
        }

        if (!_delegation.TryValidate(delegationValues.ToString(), out var subject))
        {
            // Missing key material, a bad signature, an expired token or a token
            // minted for another purpose all land here, and all fail closed.
            return Task.FromResult(AuthenticateResult.Fail("Invalid or expired delegation token."));
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, subject.SubjectId),
            new(ClaimTypes.Name, subject.SubjectId)
        };
        claims.AddRange(subject.Roles.Select(role => new Claim(ClaimTypes.Role, role)));

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    /// <summary>
    /// The background-work identity. Deliberately not called `system` and given no
    /// role any staff member holds, so a policy that requires staff cannot be
    /// satisfied by the shared key.
    /// </summary>
    private AuthenticationTicket ServiceTicket()
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "agentic-service"),
            new Claim(ClaimTypes.Name, "Agentic Service"),
            new Claim(ClaimTypes.Role, ServiceRole)
        };

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
    }

    /// <summary>
    /// Compares the presented key without leaking where it diverges. The old
    /// comparison was <c>string.Equals</c>, which short-circuits on the first
    /// differing byte.
    /// </summary>
    private static bool FixedTimeEquals(string expected, string provided)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(provided);

        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }
}
