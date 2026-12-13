using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// VULN-44 residual: the rate limiters partition on the client address, so the
/// forwarded-header trust list decides who gets to choose their own partition.
///
/// The two properties asserted here are opposite halves of the same decision:
/// with nothing configured the header must be ignored (a forged
/// <c>X-Forwarded-For</c> must not buy a new bucket), and a proxy named in
/// configuration must be trusted (otherwise the tunnel cannot be represented at
/// all). The first is proven end to end in `proofs/RUNTIME.md` §20.7; this test
/// covers the configuration plumbing for the second.
/// </summary>
public class ForwardedHeadersTrustTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public ForwardedHeadersTrustTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public void NoProxyIsTrustedByDefault()
    {
        var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var scope = factory.Services.CreateScope();
        var options = scope.ServiceProvider
            .GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        Assert.Empty(options.KnownProxies);
        Assert.Empty(options.KnownIPNetworks);
    }

    [Fact]
    public void AProxyNamedInConfigurationIsTrusted()
    {
        var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
        });

        Environment.SetEnvironmentVariable("ForwardedHeaders__KnownProxies__0", "198.51.100.7");
        try
        {
            using var scope = factory.Services.CreateScope();
            var options = scope.ServiceProvider
                .GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

            Assert.Contains(
                options.KnownProxies,
                proxy => proxy.ToString() == "198.51.100.7");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ForwardedHeaders__KnownProxies__0", null);
        }
    }
}
