using System.Net;
using MediaBrowser.Controller.QuickConnect;
using MediaBrowser.Model.QuickConnect;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services.QuickConnect;

/// <summary>
/// Approves Quick Connect requests that match an armed <see cref="QuickConnectGrant"/>, right after
/// Jellyfin creates them. The client never talks to Moonbase: it starts Quick Connect the normal way
/// and finds the request already approved when it polls. A request no grant matches is left alone,
/// so it shows its code and is approved the normal way.
/// </summary>
public class QuickConnectAutoApprover
{
    /// <summary>
    /// How long a grant stays armed. Jellyfin drops a Quick Connect request ten minutes after it
    /// is made, so a grant lasts no longer than one request would.
    /// </summary>
    public static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(10);

    private const int MaxGrants = 100;
    private const int MaxRecentAttempts = 25;

    private readonly IQuickConnect _quickConnect;
    private readonly ILogger<QuickConnectAutoApprover> _logger;
    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _approveLock = new(1, 1);
    private readonly List<QuickConnectGrant> _grants = new();
    private readonly LinkedList<QuickConnectAttempt> _recent = new();

    public QuickConnectAutoApprover(IQuickConnect quickConnect, ILogger<QuickConnectAutoApprover> logger)
        : this(quickConnect, logger, () => DateTime.UtcNow)
    {
    }

    internal QuickConnectAutoApprover(IQuickConnect quickConnect, ILogger<QuickConnectAutoApprover> logger, Func<DateTime> clock)
    {
        _quickConnect = quickConnect;
        _logger = logger;
        _clock = clock;
    }

    /// <summary>
    /// Arms one grant per user, in the order given, all expiring together.
    /// </summary>
    /// <exception cref="ArgumentException">The request is incomplete or malformed.</exception>
    /// <exception cref="InvalidOperationException">Too many grants are already armed.</exception>
    public IReadOnlyList<QuickConnectGrant> Arm(string deviceId, IReadOnlyList<string> networks, IReadOnlyList<string> userIds, string? label)
    {
        var errors = QuickConnectGrantMatcher.Validate(deviceId, networks, userIds);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", errors));
        }

        var now = _clock();
        var cleanNetworks = networks.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
        var created = new List<QuickConnectGrant>();
        var offset = 0;
        foreach (var user in userIds.Where(u => !string.IsNullOrWhiteSpace(u)))
        {
            created.Add(new QuickConnectGrant
            {
                Id = Guid.NewGuid().ToString("N"),
                Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
                DeviceId = deviceId.Trim(),
                Networks = cleanNetworks,
                UserId = Guid.Parse(user),
                // Ticks apart, so the order users were given is the order they sign in.
                CreatedUtc = now.AddTicks(offset++),
                ExpiresUtc = now + GrantLifetime,
            });
        }

        lock (_gate)
        {
            Prune(now);
            if (_grants.Count + created.Count > MaxGrants)
            {
                throw new InvalidOperationException($"No more than {MaxGrants} grants can be armed at once.");
            }

            _grants.AddRange(created);
        }

        foreach (var grant in created)
        {
            _logger.LogInformation(
                "Quick Connect grant armed for device {DeviceId} as user {UserId} until {Expires:u}",
                grant.DeviceId,
                grant.UserId,
                grant.ExpiresUtc);
        }

        return created;
    }

    /// <summary>The grants still armed, oldest first.</summary>
    public IReadOnlyList<QuickConnectGrant> ActiveGrants()
    {
        lock (_gate)
        {
            Prune(_clock());
            return _grants.OrderBy(g => g.CreatedUtc).ToList();
        }
    }

    /// <summary>Disarms a grant. False when it was already used or expired.</summary>
    public bool Revoke(string id)
    {
        lock (_gate)
        {
            return _grants.RemoveAll(g => string.Equals(g.Id, id, StringComparison.Ordinal)) > 0;
        }
    }

    /// <summary>The latest requests seen, newest first, so an admin can check a device's ID and address.</summary>
    public IReadOnlyList<QuickConnectAttempt> RecentAttempts()
    {
        lock (_gate)
        {
            return _recent.ToList();
        }
    }

    /// <summary>
    /// Looks at a request Jellyfin just created and approves it when a grant matches, using that
    /// grant up. Never throws: the request carries on unapproved whatever goes wrong here.
    /// </summary>
    /// <param name="request">The request returned by Jellyfin's Initiate endpoint.</param>
    /// <param name="remoteAddress">The caller's address, after Jellyfin's own proxy handling.</param>
    /// <param name="untrustedProxy">True when the request still carries a forwarding header, which
    /// means it came through a proxy Jellyfin doesn't trust and the address is the proxy's.</param>
    public async Task<QuickConnectAttempt> HandleInitiatedAsync(QuickConnectResult request, IPAddress? remoteAddress, bool untrustedProxy)
    {
        var attempt = new QuickConnectAttempt
        {
            DeviceId = request.DeviceId,
            DeviceName = request.DeviceName,
            AppName = request.AppName,
            RemoteAddress = remoteAddress == null ? null : QuickConnectGrantMatcher.Normalize(remoteAddress).ToString(),
            TimeUtc = _clock(),
        };

        // Quiet when nothing is armed, which is nearly always: every normal Quick Connect
        // request passes through here.
        bool anyArmed;
        lock (_gate)
        {
            Prune(attempt.TimeUtc);
            anyArmed = _grants.Count > 0;
        }

        if (!anyArmed)
        {
            return attempt;
        }

        try
        {
            await DecideAsync(request, remoteAddress, untrustedProxy, attempt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            attempt.Outcome = QuickConnectAttempt.OutcomeFailed;
            attempt.Detail = "Approving the request failed, so it needs approving the normal way. The grant is still armed.";
            _logger.LogWarning(ex, "Quick Connect auto-approval failed for device {DeviceId}", request.DeviceId);
        }

        Remember(attempt);
        return attempt;
    }

    private async Task DecideAsync(QuickConnectResult request, IPAddress? remoteAddress, bool untrustedProxy, QuickConnectAttempt attempt)
    {
        if (untrustedProxy)
        {
            attempt.Outcome = QuickConnectAttempt.OutcomeUntrustedProxy;
            attempt.Detail = "The request came through a proxy that isn't in Jellyfin's Known Proxies, so its real address is unknown.";
            return;
        }

        // One approval at a time, so two requests can't both take the same grant.
        await _approveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            QuickConnectGrant? grant;
            lock (_gate)
            {
                grant = QuickConnectGrantMatcher.FindGrant(_grants, request.DeviceId, remoteAddress, _clock());
            }

            if (grant == null)
            {
                attempt.Outcome = QuickConnectAttempt.OutcomeNoGrant;
                return;
            }

            attempt.GrantId = grant.Id;
            attempt.Label = grant.Label;

            await _quickConnect.AuthorizeRequest(grant.UserId, request.Code).ConfigureAwait(false);

            lock (_gate)
            {
                _grants.Remove(grant);
            }

            attempt.Outcome = QuickConnectAttempt.OutcomeApproved;
            attempt.UserId = grant.UserId.ToString("N");
            _logger.LogInformation(
                "Quick Connect request from device {DeviceId} ({DeviceName}) at {Address} approved as user {UserId}; grant used up",
                request.DeviceId,
                request.DeviceName,
                attempt.RemoteAddress,
                grant.UserId);
        }
        finally
        {
            _approveLock.Release();
        }
    }

    private void Prune(DateTime now) => _grants.RemoveAll(g => g.ExpiresUtc <= now);

    private void Remember(QuickConnectAttempt attempt)
    {
        lock (_gate)
        {
            _recent.AddFirst(attempt);
            while (_recent.Count > MaxRecentAttempts)
            {
                _recent.RemoveLast();
            }
        }
    }
}

/// <summary>One Quick Connect request seen while a grant was armed. Holds no code or secret.</summary>
public class QuickConnectAttempt
{
    public const string OutcomeApproved = "approved";
    public const string OutcomeNoGrant = "noGrant";
    public const string OutcomeUntrustedProxy = "untrustedProxy";
    public const string OutcomeFailed = "failed";

    public DateTime TimeUtc { get; set; }
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? AppName { get; set; }
    public string? RemoteAddress { get; set; }
    public string Outcome { get; set; } = OutcomeNoGrant;
    public string? GrantId { get; set; }
    public string? Label { get; set; }
    public string? UserId { get; set; }
    public string? Detail { get; set; }
}
