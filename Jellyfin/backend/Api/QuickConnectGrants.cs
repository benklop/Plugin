using System.Net;
using MediaBrowser.Controller.QuickConnect;
using MediaBrowser.Model.QuickConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Api;

/// <summary>
/// One-shot Quick Connect approvals. An admin arms a grant for a device ID, the networks it calls
/// from, and a user; the next matching Quick Connect request is approved as that user the moment
/// Jellyfin creates it. A grant is used up by that request or lapses after Jellyfin's 10 minute
/// Quick Connect timeout, and lives in memory only. Clients need nothing from Moonbase.
/// </summary>
public class QuickConnectGrants
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly List<Grant> _grants = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ILogger<QuickConnectGrants> _logger;

    public QuickConnectGrants(ILogger<QuickConnectGrants> logger) => _logger = logger;

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    internal sealed record Grant(string DeviceId, IPNetwork[] Networks, Guid UserId, DateTime Expires);

    /// <summary>Arms one grant per user, approved in the order given.</summary>
    public void Arm(string deviceId, IEnumerable<string> networks, IEnumerable<Guid> userIds)
    {
        var parsed = networks.Select(ParseNetwork).ToArray();
        var expires = Clock() + Lifetime;
        lock (_grants)
        {
            _grants.RemoveAll(g => g.Expires <= Clock());
            _grants.AddRange(userIds.Select(u => new Grant(deviceId, parsed, u, expires)));
        }
    }

    /// <summary>
    /// Approves a request Jellyfin just created when a grant matches, using that grant up.
    /// Never throws: an unmatched or failed request stays for the normal Quick Connect flow.
    /// </summary>
    public async Task<bool> TryApproveAsync(IQuickConnect quickConnect, QuickConnectResult request, IPAddress? address)
    {
        if (address == null)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            Grant? grant;
            lock (_grants)
            {
                _grants.RemoveAll(g => g.Expires <= Clock());
                grant = _grants.FirstOrDefault(g => g.DeviceId == request.DeviceId && g.Networks.Any(n => n.Contains(address)));
            }

            if (grant == null)
            {
                return false;
            }

            await quickConnect.AuthorizeRequest(grant.UserId, request.Code).ConfigureAwait(false);
            lock (_grants)
            {
                _grants.Remove(grant);
            }

            _logger.LogInformation("Quick Connect from device {DeviceId} at {Address} approved as user {UserId}", request.DeviceId, address, grant.UserId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Quick Connect grant for device {DeviceId} could not be applied", request.DeviceId);
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Reads "100.64.1.5" as a single host, or a CIDR range such as "192.168.8.0/24".</summary>
    internal static IPNetwork ParseNetwork(string text)
    {
        text = text.Trim();
        if (text.Contains('/', StringComparison.Ordinal))
        {
            return IPNetwork.Parse(text);
        }

        var address = IPAddress.Parse(text);
        return new IPNetwork(address, address.GetAddressBytes().Length * 8);
    }
}

/// <summary>Runs after Jellyfin's own POST /QuickConnect/Initiate and offers the new request to the grants.</summary>
public class QuickConnectInitiateFilter : IAsyncActionFilter
{
    private readonly QuickConnectGrants _grants;
    private readonly IQuickConnect _quickConnect;

    public QuickConnectInitiateFilter(QuickConnectGrants grants, IQuickConnect quickConnect)
    {
        _grants = grants;
        _quickConnect = quickConnect;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next().ConfigureAwait(false);
        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "QuickConnect", ActionName: "InitiateQuickConnect" }
            && executed.Result is ObjectResult { Value: QuickConnectResult request }
            // A forwarding header that Jellyfin left in place came through a proxy missing from
            // Known Proxies, so the address below would be the proxy's, not the device's.
            && !context.HttpContext.Request.Headers.ContainsKey("X-Forwarded-For"))
        {
            await _grants.TryApproveAsync(_quickConnect, request, context.HttpContext.Connection.RemoteIpAddress).ConfigureAwait(false);
        }
    }
}

[ApiController]
[Route("Moonfin/Admin/QuickConnect/Grants")]
[Authorize(Policy = "RequiresElevation")]
public class QuickConnectGrantsController : ControllerBase
{
    private readonly QuickConnectGrants _grants;

    public QuickConnectGrantsController(QuickConnectGrants grants) => _grants = grants;

    /// <summary>
    /// Arms one grant per user for the device. Each is used up by one matching Quick Connect
    /// request, or lapses after 10 minutes.
    /// </summary>
    [HttpPost]
    public ActionResult Arm([FromBody] ArmRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceId) || request.Networks is not { Count: > 0 } || request.UserIds is not { Count: > 0 })
        {
            return BadRequest("deviceId, networks and userIds are all required.");
        }

        try
        {
            _grants.Arm(request.DeviceId, request.Networks, request.UserIds);
        }
        catch (FormatException ex)
        {
            return BadRequest(ex.Message);
        }

        return NoContent();
    }

    public class ArmRequest
    {
        public string? DeviceId { get; set; }

        public List<string>? Networks { get; set; }

        public List<Guid>? UserIds { get; set; }
    }
}
