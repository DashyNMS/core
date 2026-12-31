using System.Globalization;

namespace DesktopNMS.Core.Api;

/// <summary>An address family, by its IP version, as LibreNMS's <c>bgp_family</c> filter takes it.</summary>
public enum BgpAddressFamily
{
    IPv4 = 4,
    IPv6 = 6,
}

/// <summary>
/// What LibreNMS can narrow the network's BGP sessions by before sending them
/// (#221). Everything left null is left out, and what's set has to match
/// together. LibreNMS refuses an address it can't read with a 400.
/// </summary>
public sealed record BgpSessionFilter
{
    /// <summary>The AS of the device the session is on.</summary>
    public long? LocalAs { get; init; }

    public long? RemoteAs { get; init; }

    /// <summary>In any spelling: LibreNMS expands an IPv6 address to the form it stores.</summary>
    public string? LocalAddress { get; init; }

    /// <summary>The peer's address.</summary>
    public string? PeerAddress { get; init; }

    /// <summary>idle, connect, active, opensent, openconfirm or established.</summary>
    public string? State { get; init; }

    /// <summary>The family of the session's local address, which isn't always that of the routes it carries.</summary>
    public BgpAddressFamily? Family { get; init; }

    internal string ToQueryString()
    {
        var parts = new (string Name, string? Value)[]
        {
            ("asn", LocalAs?.ToString(CultureInfo.InvariantCulture)),
            ("remote_asn", RemoteAs?.ToString(CultureInfo.InvariantCulture)),
            ("local_address", LocalAddress?.Trim()),
            ("remote_address", PeerAddress?.Trim()),
            ("bgp_state", State?.Trim()),
            ("bgp_family", Family is { } family ? ((int)family).ToString(CultureInfo.InvariantCulture) : null),
        };

        var query = string.Join('&', parts.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => p.Name + "=" + Uri.EscapeDataString(p.Value!)));
        return query.Length == 0 ? string.Empty : "?" + query;
    }
}
