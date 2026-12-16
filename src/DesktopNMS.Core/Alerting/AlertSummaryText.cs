using DesktopNMS.Core.Localisation;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Alerting;

/// <summary>One new problem, as the summary notification needs it.</summary>
public sealed record AlertSummaryItem(AlertSeverity Severity, string Device, string Rule, string? Location);

/// <summary>
/// The text of the notification shown when several alerts arrive in one
/// poll: "3 new critical alerts", the worst one ("core-sw-02 — High
/// temperature"), then "+2 more", with "in Rack 3" when they all share a
/// location. The text is in the current interface language (#169).
/// </summary>
public static class AlertSummaryText
{
    public static (string Title, string Body, string? Detail) Build(IReadOnlyList<AlertSummaryItem> problems)
    {
        ArgumentNullException.ThrowIfNull(problems);

        if (problems.Count == 0)
        {
            return (Strings.AlertUpdates_Title, Strings.AlertUpdates_Body, null);
        }

        // A whole title per severity, as other languages inflect the words around it.
        var severities = problems.Select(p => p.Severity).Distinct().ToList();
        var stem = severities.Count != 1 ? "NewAlerts" : severities[0] switch
        {
            AlertSeverity.Critical => "NewCriticalAlerts",
            AlertSeverity.Warning => "NewWarningAlerts",
            _ => "NewAlerts",
        };

        var title = CoreText.Plural(stem, problems.Count);

        // The worst first; among equals, the order they arrived in.
        var lead = problems
            .Select((p, index) => (p, index))
            .OrderByDescending(x => x.p.Severity)
            .ThenBy(x => x.index)
            .First().p;

        var body = string.IsNullOrWhiteSpace(lead.Rule) ? lead.Device : CoreText.Format(Strings.DeviceAndRule, lead.Device, lead.Rule);

        if (problems.Count == 1)
        {
            return (title, body, null);
        }

        var locations = problems.Select(p => p.Location?.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var more = problems.Count - 1;
        return (title, body, locations.Count == 1 && !string.IsNullOrWhiteSpace(locations[0])
            ? CoreText.Plural("MoreAlertsIn", more, locations[0])
            : CoreText.Plural("MoreAlerts", more));
    }
}
