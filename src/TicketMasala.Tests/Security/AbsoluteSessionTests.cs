using System.Globalization;
using Microsoft.Extensions.Configuration;
using TicketMasala.Web.Security;
using Xunit;

namespace TicketMasala.Tests.Security;

public class AbsoluteSessionTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] pairs)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)))
            .Build();

    private static string Stamp(DateTimeOffset when)
        => when.ToString("O", CultureInfo.InvariantCulture);

    [Fact]
    public void HasExpired_IsFalseWithinTheCap()
    {
        var now = DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture);

        Assert.False(AbsoluteSessionPolicy.HasExpired(
            Stamp(now.AddHours(-1)), now, TimeSpan.FromHours(12)));
    }

    [Fact]
    public void HasExpired_IsTrueJustPastTheCap()
    {
        var now = DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture);

        Assert.True(AbsoluteSessionPolicy.HasExpired(
            Stamp(now.AddMinutes(-721)), now, TimeSpan.FromHours(12)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-date")]
    public void HasExpired_IsTrueWithoutAUsableStamp(string? startedAt)
    {
        var now = DateTimeOffset.UtcNow;

        Assert.True(AbsoluteSessionPolicy.HasExpired(startedAt, now, TimeSpan.FromHours(12)));
    }

    [Fact]
    public void HasExpired_IsTrueForAStampInTheFuture()
    {
        var now = DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture);

        Assert.True(AbsoluteSessionPolicy.HasExpired(
            Stamp(now.AddHours(2)), now, TimeSpan.FromHours(12)));
    }

    [Fact]
    public void HasExpired_UsesTheSuppliedLifetime()
    {
        var now = DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture);
        var startedAt = Stamp(now.AddMinutes(-90));

        Assert.False(AbsoluteSessionPolicy.HasExpired(startedAt, now, TimeSpan.FromHours(12)));
        Assert.True(AbsoluteSessionPolicy.HasExpired(startedAt, now, TimeSpan.FromMinutes(60)));
    }

    [Fact]
    public void LifetimeFrom_ReadsTheConfigurationValue()
    {
        var lifetime = AbsoluteSessionPolicy.LifetimeFrom(
            Config((AbsoluteSessionPolicy.ConfigurationKey, "90")));

        Assert.Equal(TimeSpan.FromMinutes(90), lifetime);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-30")]
    [InlineData("nonsense")]
    public void LifetimeFrom_FallsBackRatherThanDisablingTheCap(string? configured)
    {
        var lifetime = AbsoluteSessionPolicy.LifetimeFrom(
            Config((AbsoluteSessionPolicy.ConfigurationKey, configured)));

        Assert.Equal(AbsoluteSessionPolicy.DefaultLifetime, lifetime);
    }

    [Fact]
    public void DefaultLifetime_IsBounded()
    {
        Assert.True(AbsoluteSessionPolicy.DefaultLifetime > TimeSpan.Zero);
        Assert.True(AbsoluteSessionPolicy.DefaultLifetime <= TimeSpan.FromHours(24));
    }
}
