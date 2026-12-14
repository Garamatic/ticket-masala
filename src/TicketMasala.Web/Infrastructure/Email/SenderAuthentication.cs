using System.Text.RegularExpressions;

namespace TicketMasala.Web.Infrastructure.Email;

/// <summary>
/// The outcome of deciding whether an inbound email may become a ticket.
/// </summary>
/// <param name="Accepted">Whether the message may be processed at all.</param>
/// <param name="Verified">
/// Whether a receiver actually vouched for the sender (SPF, DKIM or DMARC all
/// pass). An accepted message is not necessarily verified: an operator can allow
/// unauthenticated mail, and this service then records that it did.
/// </param>
/// <param name="Mechanism">`dmarc`, `spf+dkim`, `unverified` (accepted on purpose), or `none`.</param>
/// <param name="Reason">Why the decision went this way, for the log line.</param>
public sealed record SenderVerdict(bool Accepted, bool Verified, string Mechanism, string Reason)
{
    public static SenderVerdict Refuse(string reason) => new(false, false, "none", reason);
}

/// <summary>
/// Decides whether the <c>From:</c> address of an inbound email may be believed (T-05).
///
/// The application never talks SMTP to the sender, so it cannot run SPF, DKIM or
/// DMARC itself: the receiver that delivered the message is the only party that
/// can, and it records the outcome in <c>Authentication-Results</c>. This type
/// reads that header and decides, which is why it is pure — every rule here can be
/// tested without a mail server, and the case that matters (a forged
/// <c>From:</c> with no header at all) is a plain string in a unit test.
///
/// A message is refused when its domain is not on the operator's allow-list, and
/// when no authentication result vouches for the sender while verification is
/// required. "No header" is the forged-mail case, so it fails closed.
/// </summary>
public static class SenderAuthentication
{
    private static readonly Regex ResultPattern = new(
        @"\b(spf|dkim|dmarc)\s*=\s*([a-z]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DmarcFromPattern = new(
        @"header\.from\s*=\s*([^;\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The domain of an address, lower-cased, or null when it has none.</summary>
    public static string? DomainOf(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var at = address.LastIndexOf('@');
        if (at < 0 || at == address.Length - 1)
        {
            // `Name <a@b>` reaching here means somebody stripped the brackets badly.
            var bracketed = address.LastIndexOf('<');
            var close = address.LastIndexOf('>');
            if (bracketed >= 0 && close > bracketed)
            {
                return DomainOf(address[(bracketed + 1)..close]);
            }
            return null;
        }

        var domain = address[(at + 1)..].Trim().Trim('>', ')', '"').ToLowerInvariant();
        return domain.Length == 0 ? null : domain;
    }

    public static SenderVerdict Evaluate(
        string? fromAddress,
        IEnumerable<string>? authenticationResults,
        bool requireAuthentication,
        IReadOnlyCollection<string>? allowedDomains = null)
    {
        var domain = DomainOf(fromAddress);
        if (domain is null)
        {
            return SenderVerdict.Refuse("from-address-missing-or-unparseable");
        }

        if (allowedDomains is { Count: > 0 }
            && !allowedDomains.Any(d => string.Equals(d.Trim(), domain, StringComparison.OrdinalIgnoreCase)))
        {
            return SenderVerdict.Refuse($"domain-not-allowed:{domain}");
        }

        var spf = "none";
        var dkim = "none";
        var dmarc = "none";
        string? dmarcFrom = null;

        foreach (var value in authenticationResults ?? Array.Empty<string>())
        {
            foreach (Match match in ResultPattern.Matches(value))
            {
                var name = match.Groups[1].Value.ToLowerInvariant();
                var result = match.Groups[2].Value.ToLowerInvariant();
                switch (name)
                {
                    case "spf": spf = result; break;
                    case "dkim": dkim = result; break;
                    case "dmarc": dmarc = result; break;
                }
            }

            var from = DmarcFromPattern.Match(value);
            if (from.Success)
            {
                dmarcFrom = from.Groups[1].Value.Trim().Trim(';').ToLowerInvariant();
            }
        }

        // DMARC is the only result that is about the From: domain rather than the
        // envelope, so it counts only when it is aligned with the address we read.
        if (dmarc == "pass" && (dmarcFrom is null || dmarcFrom == domain))
        {
            return new SenderVerdict(true, true, "dmarc", $"dmarc=pass header.from={domain}");
        }

        if (spf == "pass" && dkim == "pass")
        {
            return new SenderVerdict(true, true, "spf+dkim", "spf=pass dkim=pass");
        }

        var summary = $"spf={spf} dkim={dkim} dmarc={dmarc} header.from={dmarcFrom ?? "absent"}";
        if (requireAuthentication)
        {
            return SenderVerdict.Refuse($"unauthenticated:{summary}");
        }

        return new SenderVerdict(true, false, "unverified", $"accepted without authentication: {summary}");
    }
}
