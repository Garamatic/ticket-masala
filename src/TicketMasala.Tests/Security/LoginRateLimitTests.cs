using Microsoft.AspNetCore.RateLimiting;
using TicketMasala.Web.Infrastructure.RateLimiting;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// The login budget, and the lockout it caused before it was split.
///
/// Reproduced live: six reloads of /Identity/Account/Login spent the per-address
/// attempt budget and the page answered 429 to everything afterwards. A citizen
/// behind a shared address could not sign in at all. These tests pin the two
/// halves of the fix — a page load cannot spend an attempt, and an attempt keeps
/// the configured cap.
/// </summary>
public class LoginRateLimitTests
{
    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public void A_page_load_gets_its_own_budget_and_its_own_partition(string method)
    {
        Assert.NotEqual(
            LoginRateLimitPolicy.PartitionKey("203.0.113.7", "POST"),
            LoginRateLimitPolicy.PartitionKey("203.0.113.7", method));

        Assert.Equal(
            100,
            LoginRateLimitPolicy.PermitLimitFor(method, attemptPermitLimit: 5));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("post")]
    public void An_attempt_keeps_the_configured_cap(string method)
    {
        Assert.Equal(5, LoginRateLimitPolicy.PermitLimitFor(method, attemptPermitLimit: 5));
    }

    [Fact]
    public void The_partition_key_separates_callers_and_methods()
    {
        var a = LoginRateLimitPolicy.PartitionKey("203.0.113.7", "POST");
        var b = LoginRateLimitPolicy.PartitionKey("203.0.113.8", "POST");

        Assert.NotEqual(a, b);
        Assert.Equal("203.0.113.7:POST", a);
        Assert.Equal("unknown:GET", LoginRateLimitPolicy.PartitionKey(null, "GET"));
    }

    [Fact]
    public void The_policy_name_is_the_one_the_page_asks_for()
    {
        Assert.Equal("login", LoginRateLimitPolicy.Name);
    }
}
