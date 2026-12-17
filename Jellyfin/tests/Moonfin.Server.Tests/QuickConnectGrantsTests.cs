using System.Net;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.QuickConnect;
using MediaBrowser.Model.QuickConnect;
using Moonfin.Server.Api;
using Xunit;

namespace Moonfin.Server.Tests;

public class QuickConnectGrantsTests
{
    private static readonly Guid Mom = Guid.NewGuid();
    private static readonly Guid Dad = Guid.NewGuid();
    private static readonly IPAddress Stick = IPAddress.Parse("100.64.1.5");

    private readonly FakeQuickConnect _qc = new();
    private readonly QuickConnectGrants _grants = new(new NoOpLogger<QuickConnectGrants>());
    private DateTime _now = new(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc);

    public QuickConnectGrantsTests() => _grants.Clock = () => _now;

    private Task<bool> Request(string code, string device = "mdm-12", IPAddress? from = null) =>
        _grants.TryApproveAsync(_qc, new QuickConnectResult("s" + code, code, _now, device, "TV", "Moonfin", "1"), from ?? Stick);

    [Fact]
    public async Task UsersAreApprovedInOrderAndEachGrantOnce()
    {
        _grants.Arm("mdm-12", new[] { "100.64.1.0/24" }, new[] { Mom, Dad });

        Assert.True(await Request("1"));
        Assert.True(await Request("2"));
        Assert.False(await Request("3"));
        Assert.Equal(new[] { (Mom, "1"), (Dad, "2") }, _qc.Authorized);
    }

    [Fact]
    public async Task OtherDevicesAddressesAndExpiredGrantsAreLeftAlone()
    {
        _grants.Arm("mdm-12", new[] { "100.64.1.5" }, new[] { Mom });

        Assert.False(await Request("1", device: "phone"));
        Assert.False(await Request("2", from: IPAddress.Parse("100.64.1.6")));
        Assert.True(await Request("3", from: IPAddress.Parse("::ffff:100.64.1.5")));

        _grants.Arm("mdm-12", new[] { "100.64.1.5" }, new[] { Dad });
        _now += QuickConnectGrants.Lifetime;
        Assert.False(await Request("4"));
        Assert.Single(_qc.Authorized);
    }

    [Fact]
    public async Task FailedApprovalKeepsTheGrant()
    {
        _grants.Arm("mdm-12", new[] { "100.64.1.5" }, new[] { Mom });
        _qc.FailNext = true;

        Assert.False(await Request("1"));
        Assert.True(await Request("2"));
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("10.0.0.0/33")]
    public void BadNetworksAreRejected(string network)
    {
        Assert.ThrowsAny<FormatException>(() => _grants.Arm("mdm-12", new[] { network }, new[] { Mom }));
    }

    private sealed class FakeQuickConnect : IQuickConnect
    {
        public List<(Guid, string)> Authorized { get; } = new();

        public bool FailNext { get; set; }

        public bool IsEnabled => true;

        public Task<bool> AuthorizeRequest(Guid userId, string code)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("boom");
            }

            Authorized.Add((userId, code));
            return Task.FromResult(true);
        }

        public QuickConnectResult TryConnect(AuthorizationInfo authorizationInfo) => throw new NotSupportedException();

        public QuickConnectResult CheckRequestStatus(string secret) => throw new NotSupportedException();

        public AuthenticationResult GetAuthorizedRequest(string secret) => throw new NotSupportedException();
    }
}
