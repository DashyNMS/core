using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Devices;

/// <summary>What a routing session or neighbour's state amounts to (#221), worst first, which is the order to list them in.</summary>
public enum RoutingCondition
{
    /// <summary>It should be up and isn't.</summary>
    Down,

    /// <summary>Working or getting there, but worth a look: a BGP session that started within the hour, or an OSPF neighbour part way to full.</summary>
    Attention,

    /// <summary>
    /// The device isn't answering LibreNMS, so the state is the last one read.
    /// After the others: it's one fault, however many sessions the device has.
    /// </summary>
    DeviceDown,

    Healthy,

    /// <summary>Shut down in the device's configuration - deliberate, not a fault.</summary>
    ShutDown,

    /// <summary>LibreNMS doesn't poll the device, so the state is the last one read, however old.</summary>
    NotMonitored,
}

/// <summary>
/// Decides which of the whole network's BGP sessions and OSPF neighbours need
/// attention (#221), so every app counts and orders the same ones.
/// </summary>
public static class RoutingFleet
{
    /// <summary>
    /// How long a BGP session has to have been up to count as settled.
    /// LibreNMS keeps no count of flaps, only how long the session has been up,
    /// so one that keeps dropping is seen as one that has only just started.
    /// </summary>
    public static readonly TimeSpan RecentStart = TimeSpan.FromHours(1);

    /// <param name="device">The session's device, or null when it isn't known, which leaves the session's own state to go by.</param>
    public static RoutingCondition Evaluate(BgpSession session, Device? device)
    {
        ArgumentNullException.ThrowIfNull(session);

        return Unread(device, session.IsAdminDown)
            ?? (!session.IsEstablished ? RoutingCondition.Down
                : StartedRecently(session) ? RoutingCondition.Attention
                : RoutingCondition.Healthy);
    }

    /// <inheritdoc cref="Evaluate(BgpSession, Device?)"/>
    public static RoutingCondition Evaluate(OspfNeighbour neighbour, Device? device)
    {
        ArgumentNullException.ThrowIfNull(neighbour);

        return Unread(device) ?? OfNeighbour(neighbour.State);
    }

    /// <inheritdoc cref="Evaluate(BgpSession, Device?)"/>
    public static RoutingCondition Evaluate(Ospfv3Neighbour neighbour, Device? device)
    {
        ArgumentNullException.ThrowIfNull(neighbour);

        return Unread(device) ?? OfNeighbour(neighbour.State);
    }

    /// <summary>Down, or worth a look. A device that is down is the device's fault rather than routing's, and is reported as such.</summary>
    public static bool IsProblem(RoutingCondition condition) => condition is RoutingCondition.Down or RoutingCondition.Attention;

    /// <summary>
    /// Established within <see cref="RecentStart"/> of the last poll. Zero isn't
    /// recent but unknown: LibreNMS stores it for a platform that doesn't say.
    /// </summary>
    private static bool StartedRecently(BgpSession session)
        => session.EstablishedSeconds > 0 && session.EstablishedSeconds < RecentStart.TotalSeconds;

    /// <summary>What the device says about anything on it, or null to go by the state itself, as when LibreNMS left out whether the device is up.</summary>
    private static RoutingCondition? Unread(Device? device, bool isShutDown = false)
        => device is { Disabled: true } ? RoutingCondition.NotMonitored
            : isShutDown ? RoutingCondition.ShutDown
            : device is { ReportedStatus: false } ? RoutingCondition.DeviceDown
            : null;

    /// <summary>Two-way is where two routers that are neither DR nor BDR on a shared segment stay, so it's as good as full.</summary>
    private static RoutingCondition OfNeighbour(string? state) => state?.Trim().ToLowerInvariant() switch
    {
        "full" or "twoway" => RoutingCondition.Healthy,
        "down" or null or "" => RoutingCondition.Down,
        _ => RoutingCondition.Attention,
    };
}
