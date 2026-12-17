using System.Net;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.QuickConnect;
using MediaBrowser.Model.QuickConnect;
using Moonfin.Server.Services.QuickConnect;
using Xunit;

namespace Moonfin.Server.Tests;

public class QuickConnectAutoApproverTests
{
    private const string Device = "mdm-12";
    private static readonly Guid Alice = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Bob = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly IPAddress StickAddress = IPAddress.Parse("100.64.1.5");

    private DateTime _now = new(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc);
    private readonly FakeQuickConnect _quickConnect = new();
    private readonly QuickConnectAutoApprover _approver;

    public QuickConnectAutoApproverTests()
    {
        _approver = new QuickConnectAutoApprover(_quickConnect, new NoOpLogger<QuickConnectAutoApprover>(), () => _now);
    }

    private static QuickConnectResult Request(string code, string deviceId = Device) =>
        new("secret-" + code, code, DateTime.UtcNow, deviceId, "Living room", "Moonfin", "1.0");

    private void Arm(params Guid[] users) =>
        _approver.Arm(Device, new[] { "100.64.1.5" }, users.Select(u => u.ToString()).ToList(), "Mom's TV");

    [Fact]
    public async Task ArmedGrantApprovesMatchingRequestAndIsUsedUp()
    {
        Arm(Alice);

        var first = await _approver.HandleInitiatedAsync(Request("111111"), StickAddress, untrustedProxy: false);
        var second = await _approver.HandleInitiatedAsync(Request("222222"), StickAddress, untrustedProxy: false);

        Assert.Equal(QuickConnectAttempt.OutcomeApproved, first.Outcome);
        Assert.Equal(QuickConnectAttempt.OutcomeNoGrant, second.Outcome);
        Assert.Equal(new[] { (Alice, "111111") }, _quickConnect.Authorized);
        Assert.Empty(_approver.ActiveGrants());
    }

    [Fact]
    public async Task SeveralUsersSignInInTheOrderTheyWereArmed()
    {
        Arm(Bob, Alice);

        await _approver.HandleInitiatedAsync(Request("111111"), StickAddress, false);
        await _approver.HandleInitiatedAsync(Request("222222"), StickAddress, false);

        Assert.Equal(new[] { (Bob, "111111"), (Alice, "222222") }, _quickConnect.Authorized);
    }

    [Fact]
    public async Task GrantLapsesAfterQuickConnectTimeout()
    {
        Arm(Alice);
        _now += QuickConnectAutoApprover.GrantLifetime;

        var attempt = await _approver.HandleInitiatedAsync(Request("111111"), StickAddress, false);

        Assert.Empty(_quickConnect.Authorized);
        Assert.Empty(_approver.ActiveGrants());
        Assert.Equal(QuickConnectAttempt.OutcomeNoGrant, attempt.Outcome);
    }

    [Fact]
    public async Task WrongDeviceOrAddressIsLeftForTheNormalFlow()
    {
        Arm(Alice);

        var otherDevice = await _approver.HandleInitiatedAsync(Request("111111", "phone"), StickAddress, false);
        var otherAddress = await _approver.HandleInitiatedAsync(Request("222222"), IPAddress.Parse("100.64.1.6"), false);
        var noAddress = await _approver.HandleInitiatedAsync(Request("333333"), null, false);

        Assert.All(new[] { otherDevice, otherAddress, noAddress }, a => Assert.Equal(QuickConnectAttempt.OutcomeNoGrant, a.Outcome));
        Assert.Empty(_quickConnect.Authorized);
        Assert.Single(_approver.ActiveGrants());
    }

    [Fact]
    public async Task UntrustedProxyNeverApproves()
    {
        Arm(Alice);

        var attempt = await _approver.HandleInitiatedAsync(Request("111111"), StickAddress, untrustedProxy: true);

        Assert.Equal(QuickConnectAttempt.OutcomeUntrustedProxy, attempt.Outcome);
        Assert.Empty(_quickConnect.Authorized);
        Assert.Single(_approver.ActiveGrants());
    }

    [Fact]
    public async Task FailedApprovalKeepsTheGrantAndDoesNotThrow()
    {
        Arm(Alice);
        _quickConnect.FailNext = true;

        var failed = await _approver.HandleInitiatedAsync(Request("111111"), StickAddress, false);
        var retried = await _approver.HandleInitiatedAsync(Request("222222"), StickAddress, false);

        Assert.Equal(QuickConnectAttempt.OutcomeFailed, failed.Outcome);
        Assert.Equal(QuickConnectAttempt.OutcomeApproved, retried.Outcome);
    }

    [Fact]
    public async Task NothingIsRecordedWhileNoGrantIsArmed()
    {
        await _approver.HandleInitiatedAsync(Request("111111"), StickAddress, false);

        Assert.Empty(_approver.RecentAttempts());
        Assert.Empty(_quickConnect.Authorized);
    }

    [Fact]
    public async Task RevokedGrantNoLongerApproves()
    {
        Arm(Alice);
        Assert.True(_approver.Revoke(_approver.ActiveGrants()[0].Id));

        await _approver.HandleInitiatedAsync(Request("111111"), StickAddress, false);

        Assert.Empty(_quickConnect.Authorized);
    }

    [Fact]
    public async Task ConcurrentRequestsCannotShareOneGrant()
    {
        Arm(Alice);
        _quickConnect.Delay = TimeSpan.FromMilliseconds(50);

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(i => _approver.HandleInitiatedAsync(Request("00000" + i), StickAddress, false)));

        Assert.Single(results, r => r.Outcome == QuickConnectAttempt.OutcomeApproved);
        Assert.Single(_quickConnect.Authorized);
    }

    [Theory]
    [InlineData("", "100.64.1.5", "11111111-1111-1111-1111-111111111111")]
    [InlineData("mdm-12", "", "11111111-1111-1111-1111-111111111111")]
    [InlineData("mdm-12", "not-an-ip", "11111111-1111-1111-1111-111111111111")]
    [InlineData("mdm-12", "100.64.1.5", "")]
    [InlineData("mdm-12", "100.64.1.5", "alice")]
    public void ArmRejectsIncompleteRequests(string device, string network, string user)
    {
        Assert.Throws<ArgumentException>(() => _approver.Arm(device, new[] { network }, new[] { user }, null));
        Assert.Empty(_approver.ActiveGrants());
    }

    private sealed class FakeQuickConnect : IQuickConnect
    {
        public List<(Guid, string)> Authorized { get; } = new();

        public bool FailNext { get; set; }

        public TimeSpan Delay { get; set; }

        public bool IsEnabled => true;

        public async Task<bool> AuthorizeRequest(Guid userId, string code)
        {
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay);
            }

            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("boom");
            }

            lock (Authorized)
            {
                Authorized.Add((userId, code));
            }

            return true;
        }

        public QuickConnectResult TryConnect(AuthorizationInfo authorizationInfo) => throw new NotSupportedException();

        public QuickConnectResult CheckRequestStatus(string secret) => throw new NotSupportedException();

        public AuthenticationResult GetAuthorizedRequest(string secret) => throw new NotSupportedException();
    }
}
