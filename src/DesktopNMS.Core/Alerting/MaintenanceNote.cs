using System.Globalization;
using System.Text.RegularExpressions;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Alerting;

/// <summary>
/// The note left on an alert that was acknowledged because its device went into
/// maintenance (#243), so whoever reads it in LibreNMS later sees why, and the
/// apps word it the same. It's kept on the server for everyone, so it's always English.
/// </summary>
public static partial class MaintenanceNote
{
    /// <summary>
    /// <c>Acknowledged from DashyNMS by maintenance window "Firmware": device group Core switches, 2 h, Skip alerts. Notes: Example change</c>
    /// </summary>
    /// <param name="covers">What the window is for, such as "device group Core switches".</param>
    /// <param name="name">The name LibreNMS gives a window with no title: the device's, group's or location's own.</param>
    public static string For(DeviceMaintenanceRequest request, string covers, string name)
    {
        ArgumentNullException.ThrowIfNull(request);

        var title = OneLine(string.IsNullOrWhiteSpace(request.Title) ? name : request.Title);
        var notes = OneLine(request.Notes);
        var start = string.IsNullOrWhiteSpace(request.Start) ? string.Empty : $" from {OneLine(request.Start)}";
        return $"Acknowledged from DashyNMS by maintenance window \"{title}\": {OneLine(covers)}, {Length(request.Duration)}{start}, "
            + ((MaintenanceBehavior)request.Behavior).ToDisplayString()
            + (notes.Length > 0 ? $". Notes: {notes}" : string.Empty);
    }

    /// <summary>
    /// Whether the last thing done to an alert was acknowledging it with
    /// <paramref name="note"/>. LibreNMS adds a line for each acknowledgement and
    /// un-acknowledgement ("… - Ack (name) …", "… - UnAck (name) …"). One whose
    /// note someone has rewritten is theirs now. An empty note says nothing about
    /// anyone, so it's true.
    /// </summary>
    internal static bool IsLastAction(string? alertNote, string note)
        => string.IsNullOrWhiteSpace(alertNote)
            || (LastAction().Match(alertNote) is { Success: true } last && alertNote[last.Index..].Contains(note, StringComparison.Ordinal));

    /// <summary>
    /// Whether acknowledging it with <paramref name="note"/> is all that has ever
    /// been done to an alert. LibreNMS may add our note to one a person had
    /// acknowledged already, when it acts on a rule's faults together, so the
    /// last line alone doesn't prove an alert is ours.
    /// </summary>
    internal static bool IsOnlyAction(string? alertNote, string note)
    {
        var actions = LastAction().Matches(alertNote ?? string.Empty).Select(m => m.Index).Order().ToList();
        return actions.Count > 0
            && actions.Zip(actions.Skip(1).Append(alertNote!.Length)).All(a => alertNote[a.First..a.Second].Contains(note, StringComparison.Ordinal));
    }

    /// <summary>On one line, and without anything that reads as one of LibreNMS's own "- Ack (name)" lines.</summary>
    private static string OneLine(string? text)
        => LastAction().Replace(Whitespace().Replace(text ?? string.Empty, " "), m => m.Value.Replace(" - ", " ", StringComparison.Ordinal)).Trim();

    /// <summary>"2 h 30 min" from LibreNMS's "2:30".</summary>
    private static string Length(string duration)
    {
        var parts = duration.Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            return duration;
        }

        return hours == 0 ? $"{minutes} min" : minutes == 0 ? $"{hours} h" : $"{hours} h {minutes} min";
    }

    [GeneratedRegex(@" - (?:Un)?Ack \(", RegexOptions.RightToLeft | RegexOptions.CultureInvariant)]
    private static partial Regex LastAction();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
