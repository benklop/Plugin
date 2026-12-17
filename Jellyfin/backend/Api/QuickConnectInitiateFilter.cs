using MediaBrowser.Model.QuickConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Moonfin.Server.Services.QuickConnect;

namespace Moonfin.Server.Api;

/// <summary>
/// Watches Jellyfin's own POST /QuickConnect/Initiate. After Jellyfin creates the request, this
/// hands it to <see cref="QuickConnectAutoApprover"/> together with the caller's address, before
/// the response goes back. Every other action passes straight through.
/// </summary>
public class QuickConnectInitiateFilter : IAsyncActionFilter
{
    internal const string ControllerName = "QuickConnect";
    internal const string ActionName = "InitiateQuickConnect";

    private readonly QuickConnectAutoApprover _approver;

    public QuickConnectInitiateFilter(QuickConnectAutoApprover approver)
    {
        _approver = approver;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next().ConfigureAwait(false);

        if (!IsInitiate(context.ActionDescriptor)
            || executed.Exception != null
            || executed.Result is not ObjectResult { Value: QuickConnectResult request }
            || string.IsNullOrEmpty(request.Code)
            || request.Authenticated)
        {
            return;
        }

        var http = context.HttpContext;

        // Jellyfin's forwarded-headers middleware consumes X-Forwarded-For from proxies listed
        // in Known Proxies. One still present means the proxy wasn't trusted, and the address
        // below is the proxy's own rather than the device's.
        var untrustedProxy = http.Request.Headers.ContainsKey("X-Forwarded-For");
        await _approver.HandleInitiatedAsync(request, http.Connection.RemoteIpAddress, untrustedProxy).ConfigureAwait(false);
    }

    internal static bool IsInitiate(Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor descriptor) =>
        descriptor is ControllerActionDescriptor action
        && string.Equals(action.ControllerName, ControllerName, StringComparison.Ordinal)
        && string.Equals(action.ActionName, ActionName, StringComparison.Ordinal)
        && action.ControllerTypeInfo.Assembly.GetName().Name == "Jellyfin.Api";
}
