using System.Net;
using System.Net.Sockets;

namespace Moonfin.Server.Services.QuickConnect;

/// <summary>
/// The decisions behind Quick Connect grants, kept free of Jellyfin services so they can
/// be tested on their own.
/// </summary>
public static class QuickConnectGrantMatcher
{
    /// <summary>
    /// Parses "100.101.102.103", "192.168.8.0/24" or an IPv6 equivalent. A bare address is
    /// read as a single host.
    /// </summary>
    public static bool TryParseNetwork(string? value, out IPNetwork network)
    {
        network = default;
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (!text.Contains('/', StringComparison.Ordinal))
        {
            if (!IPAddress.TryParse(text, out var address))
            {
                return false;
            }

            address = Normalize(address);
            network = new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
            return true;
        }

        if (!IPNetwork.TryParse(text, out var parsed))
        {
            return false;
        }

        var baseAddress = Normalize(parsed.BaseAddress);
        network = baseAddress.Equals(parsed.BaseAddress)
            ? parsed
            : new IPNetwork(baseAddress, parsed.PrefixLength - 96);
        return true;
    }

    /// <summary>Every problem with a grant request, or none when it can be armed.</summary>
    public static List<string> Validate(string? deviceId, IEnumerable<string>? networks, IEnumerable<string>? userIds)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            errors.Add("A device ID is required.");
        }

        var networkList = networks?.Where(n => !string.IsNullOrWhiteSpace(n)).ToList() ?? new List<string>();
        if (networkList.Count == 0)
        {
            errors.Add("At least one network is required, since a device ID alone can be copied.");
        }

        foreach (var network in networkList)
        {
            if (!TryParseNetwork(network, out _))
            {
                errors.Add($"Not an IP address or CIDR range: {network.Trim()}");
            }
        }

        var userList = userIds?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList() ?? new List<string>();
        if (userList.Count == 0)
        {
            errors.Add("At least one user is required.");
        }

        foreach (var user in userList)
        {
            if (!Guid.TryParse(user, out var id) || id == Guid.Empty)
            {
                errors.Add($"Not a Jellyfin user ID: {user.Trim()}");
            }
        }

        return errors;
    }

    /// <summary>
    /// The oldest live grant for this device whose networks hold the address, so a device armed
    /// for several users signs them in in the order they were armed. Device IDs are compared
    /// exactly, as Jellyfin does.
    /// </summary>
    public static QuickConnectGrant? FindGrant(
        IEnumerable<QuickConnectGrant> grants,
        string? deviceId,
        IPAddress? remoteAddress,
        DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(deviceId) || remoteAddress == null)
        {
            return null;
        }

        var address = Normalize(remoteAddress);
        return grants
            .Where(g => g.ExpiresUtc > nowUtc && string.Equals(g.DeviceId, deviceId, StringComparison.Ordinal))
            .OrderBy(g => g.CreatedUtc)
            .FirstOrDefault(g => g.Networks.Any(n => TryParseNetwork(n, out var network) && network.Contains(address)));
    }

    /// <summary>Reads an IPv4 address that arrived mapped into IPv6 as plain IPv4.</summary>
    public static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
