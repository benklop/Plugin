namespace Moonfin.Server.Services.QuickConnect;

/// <summary>
/// One armed approval: the next Quick Connect request from <see cref="DeviceId"/>, coming from an
/// address in <see cref="Networks"/>, is approved as <see cref="UserId"/>. It is used up by that
/// approval and lapses at <see cref="ExpiresUtc"/>, Jellyfin's Quick Connect timeout after it was
/// armed. Grants live in memory only, so a restart drops them.
/// </summary>
public class QuickConnectGrant
{
    public string Id { get; set; } = string.Empty;

    /// <summary>A label for the admin page, such as "Mom's living room TV".</summary>
    public string? Label { get; set; }

    /// <summary>
    /// The device ID the client sends in its authorization header. Clients choose this freely,
    /// which is why a grant also needs <see cref="Networks"/>.
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Addresses the request has to come from, as single IPs or CIDR ranges, such as the device's
    /// tailnet address or the subnet behind a site-to-site VPN.
    /// </summary>
    public List<string> Networks { get; set; } = new();

    public Guid UserId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime ExpiresUtc { get; set; }
}
