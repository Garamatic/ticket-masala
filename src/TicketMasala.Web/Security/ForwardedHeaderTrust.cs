using System.Net;

namespace TicketMasala.Web.Security;

/// <summary>
/// Decides whether <c>ForwardedHeaders</c> processing is enabled at all (VULN-62).
///
/// Clearing <c>KnownProxies</c> and <c>KnownIPNetworks</c> does <b>not</b> mean
/// "trust nobody": with both lists empty the middleware applies forwarded headers
/// from any peer, which lets a caller choose its own client address — and the rate
/// limiters partition on that address. The feature therefore has to be switched
/// off (<c>ForwardedHeaders.None</c>) rather than left with empty lists.
/// </summary>
public static class ForwardedHeaderTrust
{
    /// <summary>Configuration section listing the proxy addresses that may set the headers.</summary>
    public const string ConfigurationSection = "ForwardedHeaders:KnownProxies";

    /// <summary>
    /// Parses configured proxy addresses, skipping entries that are not IP addresses.
    /// Skipping rather than throwing keeps a typo from stopping the application; it
    /// narrows trust, which is the safe direction.
    /// </summary>
    public static IReadOnlyList<IPAddress> ParseProxies(IEnumerable<string>? configured)
    {
        if (configured is null)
        {
            return Array.Empty<IPAddress>();
        }

        var parsed = new List<IPAddress>();
        foreach (var entry in configured)
        {
            if (!string.IsNullOrWhiteSpace(entry) && IPAddress.TryParse(entry.Trim(), out var address))
            {
                parsed.Add(address);
            }
        }

        return parsed;
    }

    /// <summary>
    /// True only when at least one proxy is named. An empty list is not a
    /// restriction for the middleware — it is the absence of one.
    /// </summary>
    public static bool IsEnabled(IReadOnlyCollection<IPAddress> proxies) => proxies.Count > 0;
}
