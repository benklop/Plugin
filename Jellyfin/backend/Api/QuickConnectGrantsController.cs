using System.Net.Mime;
using MediaBrowser.Controller.QuickConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moonfin.Server.Helpers;
using Moonfin.Server.Services.QuickConnect;

namespace Moonfin.Server.Api;

/// <summary>
/// Admin endpoints for arming one-shot Quick Connect approvals. Clients never call these: a device
/// signs in with Jellyfin's own Quick Connect, and an armed grant approves it.
/// </summary>
[ApiController]
[Route("Moonfin/Admin/QuickConnect")]
[Authorize(Policy = "RequiresElevation")]
[Produces(MediaTypeNames.Application.Json)]
public class QuickConnectGrantsController : ControllerBase
{
    private readonly QuickConnectAutoApprover _approver;
    private readonly IQuickConnect _quickConnect;

    public QuickConnectGrantsController(QuickConnectAutoApprover approver, IQuickConnect quickConnect)
    {
        _approver = approver;
        _quickConnect = quickConnect;
    }

    /// <summary>Armed grants, recent requests, and whether Quick Connect is on.</summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetState()
    {
        return Ok(new
        {
            quickConnectEnabled = _quickConnect.IsEnabled,
            grantLifetimeSeconds = (int)QuickConnectAutoApprover.GrantLifetime.TotalSeconds,
            grants = _approver.ActiveGrants(),
            recent = _approver.RecentAttempts(),
        });
    }

    /// <summary>
    /// Arms one grant per user for the device. Each is used up by the first matching request,
    /// or lapses after Jellyfin's Quick Connect timeout.
    /// </summary>
    [HttpPost("Grants")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult ArmGrants([FromBody] ArmQuickConnectGrantsRequest request)
    {
        if (!_quickConnect.IsEnabled)
        {
            return Conflict(new { error = "Quick Connect is turned off in Jellyfin's dashboard." });
        }

        var userIds = request.UserIds ?? new List<string>();
        var unknown = userIds
            .Where(u => Guid.TryParse(u, out var id) && UserReflection.ResolveUser(HttpContext.RequestServices, id) == null)
            .ToList();
        if (unknown.Count > 0)
        {
            return BadRequest(new { error = "No Jellyfin user with ID " + string.Join(", ", unknown) });
        }

        try
        {
            var grants = _approver.Arm(request.DeviceId ?? string.Empty, request.Networks ?? new List<string>(), userIds, request.Label);
            return Ok(new { grants });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Disarms a grant before it is used.</summary>
    [HttpDelete("Grants/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult RevokeGrant([FromRoute] string id)
    {
        return _approver.Revoke(id) ? NoContent() : NotFound();
    }
}

public class ArmQuickConnectGrantsRequest
{
    public string? DeviceId { get; set; }
    public List<string>? Networks { get; set; }
    public List<string>? UserIds { get; set; }
    public string? Label { get; set; }
}
