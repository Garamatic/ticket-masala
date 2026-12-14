using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

namespace TicketMasala.Web.Infrastructure.RateLimiting;

/// <summary>
/// A budget for every request, including the ones no attribute mentions (T-41).
///
/// Per-endpoint policies can only be attached to actions somebody remembered to
/// decorate: 39 of this application's POST actions carry no
/// <c>[EnableRateLimiting]</c>, and enumerating them one at a time is a list that
/// grows back. A global limiter covers the gap by default — a new POST is
/// budgeted the moment it exists.
///
/// It is partitioned, for the same reason the write policy is: one shared bucket
/// would let a single caller deny the service to everybody. The partition is the
/// signed-in user when there is one, and the client address otherwise, which is
/// also the residual behind the tunnel.
/// </summary>
public static class GlobalRateLimitPolicy
{
    public static string PartitionKey(HttpContext context)
    {
        var subject = context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(subject))
        {
            return "user:" + subject;
        }

        var address = context.Connection.RemoteIpAddress?.ToString();
        return "ip:" + (string.IsNullOrEmpty(address) ? "unknown" : address);
    }

    public static RateLimitPartition<string> Partition(HttpContext context, int tokenLimit)
        => RateLimitPartition.GetTokenBucketLimiter(
            PartitionKey(context),
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = tokenLimit,
                TokensPerPeriod = 10,
                ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 5,
            });
}
