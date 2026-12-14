using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TicketMasala.Tests.IntegrationTests;
using TicketMasala.Web.Infrastructure.RateLimiting;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// The budget that covers endpoints nobody decorated (T-41).
///
/// Two properties matter and both are asserted here: the partition is per caller,
/// because one shared bucket would let a single caller deny the service to
/// everyone; and the limiter is installed as a *global* one, because a per-action
/// attribute is only present where somebody remembered it.
/// </summary>
public class GlobalRateLimitTests
{
    private static HttpContext ContextFor(string? userId, string? address)
    {
        var context = new DefaultHttpContext();
        if (userId is not null)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId)], "test"));
        }

        context.Connection.RemoteIpAddress = address is null ? null : System.Net.IPAddress.Parse(address);
        return context;
    }

    [Fact]
    public void A_signed_in_caller_is_partitioned_by_user()
    {
        var key = GlobalRateLimitPolicy.PartitionKey(ContextFor("staff-1", "10.0.0.1"));

        Assert.Equal("user:staff-1", key);
    }

    [Fact]
    public void Two_users_behind_one_address_do_not_share_a_bucket()
    {
        var first = GlobalRateLimitPolicy.PartitionKey(ContextFor("staff-1", "10.0.0.1"));
        var second = GlobalRateLimitPolicy.PartitionKey(ContextFor("staff-2", "10.0.0.1"));

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void An_anonymous_caller_falls_back_to_the_address()
    {
        var key = GlobalRateLimitPolicy.PartitionKey(ContextFor(null, "203.0.113.9"));

        Assert.Equal("ip:203.0.113.9", key);
    }

    [Fact]
    public void A_missing_address_still_produces_a_partition()
    {
        // Not null: a partition key of null would throw inside the limiter and
        // turn a missing address into a 500 on every request.
        var key = GlobalRateLimitPolicy.PartitionKey(ContextFor(null, null));

        Assert.Equal("ip:unknown", key);
    }

    [Fact]
    public void The_limiter_is_installed_globally_rather_than_per_action()
    {
        // Source-level, because the property is "there is no endpoint that can be
        // forgotten". A reflection check cannot see the limiter chain: it lives in
        // the options object built at startup.
        var source = File.ReadAllText(SourcePath("Extensions/WebApplicationBuilderExtensions.cs"));

        Assert.Contains("options.GlobalLimiter", source, StringComparison.Ordinal);
        Assert.Contains("GlobalRateLimitPolicy.Partition", source, StringComparison.Ordinal);
    }

    [Fact]
    public void No_named_limiter_is_defined_that_no_action_uses()
    {
        // The "api" and "general" limiters were named, configured and referenced
        // by nothing — decorative budgets of the kind VULN-44 found. A named
        // limiter with no attribute is dead configuration, and a reader cannot
        // tell it apart from a control that works.
        var webRoot = SourceRoot();
        var builderSource = File.ReadAllText(Path.Combine(webRoot, "Extensions", "WebApplicationBuilderExtensions.cs"));

        var defined = System.Text.RegularExpressions.Regex
            .Matches(builderSource, @"options\.Add(?:FixedWindow|SlidingWindow|TokenBucket|Concurrency)Limiter\(\s*""(?<name>[a-z]+)""")
            .Select(m => m.Groups["name"].Value)
            .ToList();

        var referenced = Directory.EnumerateFiles(webRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains("/obj/") && !path.Contains("/bin/"))
            .Select(File.ReadAllText)
            .SelectMany(text => System.Text.RegularExpressions.Regex
                .Matches(text, @"EnableRateLimiting\(\s*""(?<name>[a-z]+)""")
                .Select(m => m.Groups["name"].Value))
            .ToHashSet(StringComparer.Ordinal);

        var dead = defined.Where(name => !referenced.Contains(name)).ToList();

        Assert.Empty(dead);
    }

    private static string SourceRoot() => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "TicketMasala.Web"));

    private static string SourcePath(string relative) => Path.Combine(SourceRoot(), relative);
}
