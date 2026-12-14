using System.Net;
using BookingEngine.Api.Common.RateLimiting;

namespace BookingEngine.UnitTests;

public sealed class ClientAddressKeyTests
{
    [Fact]
    public void GetClientAddressKey_FormatsIpv4Address()
    {
        var key = RateLimitingExtensions.GetClientAddressKey(IPAddress.Parse("203.0.113.7"));

        Assert.Equal("203.0.113.7", key);
    }

    [Fact]
    public void GetClientAddressKey_NormalizesIpv4MappedIpv6Address()
    {
        var key = RateLimitingExtensions.GetClientAddressKey(IPAddress.Parse("::ffff:203.0.113.7"));

        Assert.Equal("203.0.113.7", key);
    }

    [Fact]
    public void GetClientAddressKey_GroupsIpv6AddressesBy64BitPrefix()
    {
        var firstKey = RateLimitingExtensions.GetClientAddressKey(IPAddress.Parse("2001:db8:1:2:1::1"));
        var secondKey = RateLimitingExtensions.GetClientAddressKey(IPAddress.Parse("2001:db8:1:2:ffff::abcd"));

        Assert.Equal("2001:db8:1:2::/64", firstKey);
        Assert.Equal(firstKey, secondKey);
    }

    [Fact]
    public void GetClientAddressKey_UsesUnknownForMissingAddress()
    {
        var key = RateLimitingExtensions.GetClientAddressKey(null);

        Assert.Equal("unknown", key);
    }
}