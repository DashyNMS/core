using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Devices;

/// <summary>
/// A poller group and the pollers that serve it (#243), so every app agrees
/// on when a group's devices have stopped being polled.
/// </summary>
public sealed class PollerGroupStatus
{
    /// <summary>LibreNMS's General group, for devices in no other. It isn't in the list of poller groups.</summary>
    public const int GeneralGroupId = 0;

    private PollerGroupStatus(int groupId, IReadOnlyList<Poller> pollers, int reporting)
    {
        GroupId = groupId;
        Pollers = pollers;
        Reporting = reporting;
    }

    public int GroupId { get; }

    /// <summary>Every poller that serves the group. A poller is in each group it serves.</summary>
    public IReadOnlyList<Poller> Pollers { get; }

    /// <summary>How many of <see cref="Pollers"/> are reporting, by <see cref="Poller.IsReporting"/>.</summary>
    public int Reporting { get; }

    /// <summary>
    /// Whether nothing is polling the group's devices. False when no poller says
    /// it serves the group: a plain poller, or a queue worker, doesn't say
    /// which it serves, so a group without pollers isn't known to be off.
    /// </summary>
    public bool IsOff => Pollers.Count > 0 && Reporting == 0;

    /// <summary>The status of every group that is listed, or that a poller serves, by id.</summary>
    /// <param name="pollers">From <c>Pollers.ListAsync</c>, or null when it couldn't be read, which leaves no group off.</param>
    /// <param name="groups">From <c>PollerGroups.ListAsync</c>, or null when it couldn't be read.</param>
    /// <param name="serverTimestampsAreUtc">The Settings option - see <see cref="ServerTime"/>.</param>
    public static IReadOnlyList<PollerGroupStatus> Evaluate(IReadOnlyList<Poller>? pollers, IReadOnlyList<PollerGroup>? groups, bool serverTimestampsAreUtc)
    {
        // Decided once for each poller, so one on the limit isn't reporting in one group and silent in another.
        var known = (pollers ?? []).Select(p => (Poller: p, Reporting: p.IsReporting(serverTimestampsAreUtc))).ToList();
        return (groups ?? []).Select(g => g.Id)
            .Append(GeneralGroupId)
            .Concat(known.SelectMany(p => p.Poller.GroupIds))
            .Distinct()
            .Order()
            .Select(id =>
            {
                var serving = known.Where(p => p.Poller.GroupIds.Contains(id)).ToList();
                return new PollerGroupStatus(id, serving.Select(p => p.Poller).ToList(), serving.Count(p => p.Reporting));
            })
            .ToList();
    }
}
