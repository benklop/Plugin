using System.Net;
using Moonfin.Server.Services.QuickConnect;
using Xunit;

namespace Moonfin.Server.Tests;

public class QuickConnectGrantMatcherTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc);

    private static QuickConnectGrant Grant(string device, string network, int minutesOld = 0) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        DeviceId = device,
        Networks = new List<string> { network },
        UserId = Guid.NewGuid(),
        CreatedUtc = Now.AddMinutes(-minutesOld),
        ExpiresUtc = Now.AddMinutes(10 - minutesOld),
    };

    [Theory]
    [InlineData("100.64.1.5", "100.64.1.5", true)]
    [InlineData("100.64.1.5", "100.64.1.6", false)]
    [InlineData("192.168.8.0/24", "192.168.8.77", true)]
    [InlineData("192.168.8.0/24", "192.168.9.1", false)]
    [InlineData("192.168.8.0/24", "::ffff:192.168.8.77", true)]
    [InlineData("::ffff:192.168.8.0/120", "192.168.8.77", true)]
    [InlineData("fd7a:115c:a1e0::/48", "fd7a:115c:a1e0::1234", true)]
    [InlineData(" 10.0.0.1 ", "10.0.0.1", true)]
    public void NetworksMatchAddresses(string network, string address, bool expected)
    {
        var grant = Grant("dev", network);
        var found = QuickConnectGrantMatcher.FindGrant(new[] { grant }, "dev", IPAddress.Parse(address), Now);
        Assert.Equal(expected, found != null);
    }

    [Fact]
    public void DeviceIdsMatchExactly()
    {
        var grant = Grant("mdm-12", "10.0.0.0/8");
        Assert.Null(QuickConnectGrantMatcher.FindGrant(new[] { grant }, "MDM-12", IPAddress.Parse("10.1.2.3"), Now));
        Assert.Null(QuickConnectGrantMatcher.FindGrant(new[] { grant }, "mdm-1", IPAddress.Parse("10.1.2.3"), Now));
        Assert.Null(QuickConnectGrantMatcher.FindGrant(new[] { grant }, null, IPAddress.Parse("10.1.2.3"), Now));
    }

    [Fact]
    public void OldestLiveGrantWins()
    {
        var expired = Grant("dev", "10.0.0.0/8", minutesOld: 10);
        var older = Grant("dev", "10.0.0.0/8", minutesOld: 3);
        var newer = Grant("dev", "10.0.0.0/8", minutesOld: 1);

        var found = QuickConnectGrantMatcher.FindGrant(new[] { newer, expired, older }, "dev", IPAddress.Parse("10.1.2.3"), Now);

        Assert.Same(older, found);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("10.0.0.0/33")]
    [InlineData("")]
    public void BadNetworksDoNotParse(string text)
    {
        Assert.False(QuickConnectGrantMatcher.TryParseNetwork(text, out _));
    }
}
