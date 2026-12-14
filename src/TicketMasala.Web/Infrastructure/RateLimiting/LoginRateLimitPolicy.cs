using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

namespace TicketMasala.Web.Infrastructure.RateLimiting;

/// <summary>
/// The login budget, split so that loading the sign-in page is not counted as a
/// sign-in attempt.
///
/// With a single bucket per address, six reloads of the page spent the attempt
/// budget and every later visit answered 429: measured while running the
/// delegation proof, and exactly what a household or office behind one address
/// would hit. Keying by method gives the two their own budgets; page loads get a
/// generous one because a GET cannot guess a password, and attempts keep the
/// strict configured cap.
/// </summary>
public static class LoginRateLimitPolicy
{
    public const string Name = "login";

    /// <summary>Page loads may be reloaded; attempts may not be ground.</summary>
    public const int PageLoadMultiplier = 20;

    public static string PartitionKey(string? address, string method) =>
        $"{address ?? "unknown"}:{method.ToUpperInvariant()}";

    public static int PermitLimitFor(string method, int attemptPermitLimit) =>
        HttpMethods.IsPost(method) ? attemptPermitLimit : attemptPermitLimit * PageLoadMultiplier;

    public static RateLimitPartition<string> Partition(HttpContext context, int attemptPermitLimit)
        => RateLimitPartition.GetSlidingWindowLimiter(
            PartitionKey(context.Connection.RemoteIpAddress?.ToString(), context.Request.Method),
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = PermitLimitFor(context.Request.Method, attemptPermitLimit),
                Window = TimeSpan.FromMinutes(15),
                SegmentsPerWindow = 3,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
            });
}
