using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Alerting;

/// <summary>What one alert log row means for its alert.</summary>
public enum AlertLogChange
{
    /// <summary>The alert started: a legacy alert going active, or the first fault of a rule opening.</summary>
    Raised,

    /// <summary>Another fault of an alert already raised (LibreNMS 26.10+).</summary>
    FaultAdded,

    /// <summary>One fault cleared while others, or ones never seen opening, may still be open.</summary>
    FaultCleared,

    /// <summary>The alert ended: a legacy recovery, or the last fault seen opening clearing.</summary>
    Recovered,

    Acknowledged,
    Worse,
    Better,

    /// <summary>A rule-level change row LibreNMS 26.10 logs as state 5.</summary>
    Changed,
}

/// <summary>
/// Works out what each alert log row means for its alert, so one fault of
/// several clearing isn't shown as the alert recovering. Shared by the graph
/// event markers and the MCP server's timelines (core#156).
/// </summary>
public static class AlertLogChanges
{
    /// <summary>Each timed entry's change, worked out per device and rule in time order. Entries without a time are left out.</summary>
    /// <remarks>
    /// Only the rows given are known, so a fault that opened before them and
    /// clears among them reads as <see cref="AlertLogChange.FaultCleared"/>, not
    /// <see cref="AlertLogChange.Recovered"/>: the alert may still have other faults.
    /// </remarks>
    /// <param name="earlierFaultsKnown">
    /// Whether the rows go back far enough that no fault opened before them.
    /// When false, a fault opening or clearing is never taken to start or end
    /// its alert - a fault opened earlier may still be open - so it reads as
    /// <see cref="AlertLogChange.FaultAdded"/> or <see cref="AlertLogChange.FaultCleared"/>.
    /// Rows without a fault (legacy alerts) say what they mean either way.
    /// </param>
    public static IReadOnlyDictionary<AlertLogEntry, AlertLogChange> Describe(IEnumerable<AlertLogEntry> entries, bool earlierFaultsKnown = true)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var changes = new Dictionary<AlertLogEntry, AlertLogChange>(ReferenceEqualityComparer.Instance);
        foreach (var rule in entries.Where(e => e.TimeLogged is not null).GroupBy(e => (e.DeviceId, e.RuleId)))
        {
            var open = new HashSet<int>();
            foreach (var entry in rule.OrderBy(e => e.TimeLogged).ThenBy(e => e.Id))
            {
                changes[entry] = ChangeOf(entry, open, earlierFaultsKnown);
            }
        }

        return changes;
    }

    private static AlertLogChange ChangeOf(AlertLogEntry entry, HashSet<int> open, bool earlierFaultsKnown)
    {
        if (entry.FaultId is { } fault)
        {
            switch (entry.StateValue)
            {
                case (int)AlertState.Active:
                    var first = open.Count == 0;
                    open.Add(fault);
                    return first && earlierFaultsKnown ? AlertLogChange.Raised : AlertLogChange.FaultAdded;

                case (int)AlertState.Recovered:
                    // Only a fault seen opening, clearing the last one, is known to end the alert.
                    return open.Remove(fault) && open.Count == 0 && earlierFaultsKnown ? AlertLogChange.Recovered : AlertLogChange.FaultCleared;
            }
        }

        return entry.StateValue switch
        {
            (int)AlertState.Recovered => AlertLogChange.Recovered,
            (int)AlertState.Acknowledged => AlertLogChange.Acknowledged,
            (int)AlertState.Worse => AlertLogChange.Worse,
            (int)AlertState.Better => AlertLogChange.Better,
            5 => AlertLogChange.Changed,

            // Active, and any state LibreNMS adds later, as AlertState.FromValue reads it.
            _ => AlertLogChange.Raised,
        };
    }
}
