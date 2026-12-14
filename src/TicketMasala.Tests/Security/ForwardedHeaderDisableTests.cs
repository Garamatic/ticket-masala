using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TicketMasala.Web.Security;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// VULN-62: clearing the trust lists does not disable forwarded-header processing —
/// with both lists empty the middleware trusts every peer, which hands the caller
/// the client address the rate limiters partition on. These tests pin the rule that
/// no named proxy means the feature is off.
/// </summary>
public class ForwardedHeaderDisableTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public ForwardedHeaderDisableTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    private ForwardedHeadersOptions OptionsWith(params (string Key, string Value)[] settings)
    {
        var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)));
        });

        return factory.Services
            .GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
    }

    [Fact]
    public void NoNamedProxy_DisablesForwardedHeadersEntirely()
    {
        var options = OptionsWith();

        Assert.Equal(ForwardedHeaders.None, options.ForwardedHeaders);
        Assert.Empty(options.KnownProxies);
    }

    [Fact]
    public void NamedProxy_EnablesForwardedHeadersAndTrustsOnlyThatAddress()
    {
        var options = OptionsWith((ForwardedHeaderTrust.ConfigurationSection + ":0", "203.0.113.5"));

        Assert.True(options.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedFor));
        Assert.True(options.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedProto));
        Assert.Contains(IPAddress.Parse("203.0.113.5"), options.KnownProxies);
        Assert.DoesNotContain(IPAddress.Loopback, options.KnownProxies);
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("")]
    [InlineData("203.0.113.5/24")]
    public void UnusableProxyEntry_LeavesTheFeatureOff(string value)
    {
        var options = OptionsWith((ForwardedHeaderTrust.ConfigurationSection + ":0", value));

        Assert.Equal(ForwardedHeaders.None, options.ForwardedHeaders);
        Assert.Empty(options.KnownProxies);
    }

    [Fact]
    public void ParseProxies_SkipsUnparsableEntriesAndKeepsTheRest()
    {
        var parsed = ForwardedHeaderTrust.ParseProxies(new[] { "203.0.113.5", "nonsense", " ", "2001:db8::1" });

        Assert.Equal(2, parsed.Count);
        Assert.Contains(IPAddress.Parse("2001:db8::1"), parsed);
    }

    [Fact]
    public void IsEnabled_IsFalseForAnEmptyList()
    {
        Assert.False(ForwardedHeaderTrust.IsEnabled(Array.Empty<IPAddress>()));
        Assert.True(ForwardedHeaderTrust.IsEnabled(new[] { IPAddress.Loopback }));
    }
}
