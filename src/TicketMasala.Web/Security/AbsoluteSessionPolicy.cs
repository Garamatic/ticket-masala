using System.Globalization;

namespace TicketMasala.Web.Security;

/// <summary>
/// Bounds how long a staff session may live in total, regardless of activity (T-31).
/// Sliding expiration alone renews the cookie on every request, so a stolen cookie
/// stays valid for as long as the holder keeps using it. The start time travels in
/// the authentication ticket's items, which survive both sliding renewal and the
/// security-stamp refresh, so the cap cannot be reset by staying active.
/// </summary>
public static class AbsoluteSessionPolicy
{
    /// <summary>Ticket item holding the sign-in instant, in round-trip ("O") form.</summary>
    public const string StartedAtItemKey = "session_started_utc";

    /// <summary>Default total lifetime when <c>Session:AbsoluteLifetimeMinutes</c> is unset.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(12);

    public const string ConfigurationKey = "Session:AbsoluteLifetimeMinutes";

    /// <summary>
    /// Reads the configured cap, falling back to <see cref="DefaultLifetime"/>.
    /// A non-positive or unparsable value falls back rather than disabling the cap:
    /// a missing setting must not silently mean "sessions live forever".
    /// </summary>
    public static TimeSpan LifetimeFrom(IConfiguration configuration)
    {
        // Parsed here rather than through GetValue<int?>, which throws on a typo:
        // a malformed setting should leave the cap at its bounded default, not
        // stop the application from starting and not lift the cap.
        var raw = configuration[ConfigurationKey];
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
               && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : DefaultLifetime;
    }

    /// <summary>
    /// True when a session started at <paramref name="startedAt"/> may no longer be
    /// used. An absent or unparsable stamp counts as expired: a ticket minted before
    /// this control existed, or by a path that skipped <c>OnSigningIn</c>, has no
    /// bounded lifetime, so it is refused rather than granted one silently.
    /// </summary>
    public static bool HasExpired(string? startedAt, DateTimeOffset now, TimeSpan lifetime)
    {
        if (string.IsNullOrWhiteSpace(startedAt))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(
                startedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var started))
        {
            return true;
        }

        var elapsed = now - started;

        // A stamp in the future means the clock moved or the value was forged;
        // treat both as unusable rather than as a freshly started session.
        if (elapsed < TimeSpan.Zero)
        {
            return true;
        }

        return elapsed > lifetime;
    }
}
