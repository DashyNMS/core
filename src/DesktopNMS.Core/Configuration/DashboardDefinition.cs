using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace DesktopNMS.Core.Configuration;

/// <summary>
/// One named dashboard and its own widget layout (desktop#93). Several of
/// these live in <see cref="AppSettings.Dashboards"/>, so someone can keep a
/// wall-screen overview apart from a working layout instead of crowding
/// both onto one canvas.
/// </summary>
public sealed class DashboardDefinition
{
    /// <summary>The name a dashboard gets when it has none - also what the single layout from before several dashboards existed is called.</summary>
    public const string DefaultName = "Dashboard";

    /// <summary>Long enough for "Core switches - north campus", short enough to fit the switcher.</summary>
    public const int MaxNameLength = 60;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = DefaultName;

    public List<DashboardWidget> Widgets { get; set; } = new();

    /// <summary>
    /// The saved custom map this dashboard shows full-page instead of a
    /// widget grid (desktop#788), or null for an ordinary grid dashboard. A
    /// wall screen often wants one diagram, not a layout of tiles. The map
    /// lives in the custom map store, so a dashboard whose map was deleted
    /// keeps the id and the app shows that it's missing.
    /// </summary>
    public string? CustomMapId { get; set; }

    /// <summary>Shows <see cref="CustomMapId"/> rather than <see cref="Widgets"/>.</summary>
    [JsonIgnore]
    public bool IsCustomMap => CustomMapId is not null;

    public DashboardDefinition Clone() => new()
    {
        Id = Id,
        Name = Name,
        Widgets = Widgets.Select(w => w.Clone()).ToList(),
        CustomMapId = CustomMapId,
    };

    /// <summary>
    /// A copy with a fresh id for it and every widget - for Duplicate and
    /// Import, where reusing ids would let two dashboards share a widget's
    /// per-widget state.
    /// </summary>
    public DashboardDefinition CopyWithNewIds(string name)
    {
        var copy = Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = name;
        foreach (var widget in copy.Widgets)
        {
            widget.Id = Guid.NewGuid().ToString("N");
        }

        return copy;
    }

    /// <summary>Clamps anything a hand-edited settings or dashboard file could have made nonsensical.</summary>
    public void Normalise()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = Guid.NewGuid().ToString("N");
        Name = CleanName(Name);
        Widgets ??= new List<DashboardWidget>();
        CustomMapId = string.IsNullOrWhiteSpace(CustomMapId) ? null : CustomMapId.Trim();

        // A map dashboard never shows widgets, so it keeps none: otherwise a
        // hand-edited file could carry a hidden layout into Duplicate and Export.
        if (IsCustomMap) Widgets.Clear();
        Widgets.RemoveAll(w => w is null);
        foreach (var widget in Widgets)
        {
            widget.Normalise();
        }
    }

    /// <summary>Trimmed and capped, or <see cref="DefaultName"/> when blank.</summary>
    public static string CleanName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return DefaultName;
        }

        return trimmed.Length > MaxNameLength ? trimmed[..MaxNameLength].TrimEnd() : trimmed;
    }

    /// <summary>
    /// <paramref name="name"/>, or "name 2", "name 3" … when another
    /// dashboard already has it - two dashboards both called "Wireless"
    /// can't be told apart in the switcher.
    /// </summary>
    public static string UniqueName(string? name, IEnumerable<DashboardDefinition> others, string? exceptId = null)
    {
        var wanted = CleanName(name);
        var taken = new HashSet<string>(
            others.Where(d => d.Id != exceptId).Select(d => d.Name),
            StringComparer.CurrentCultureIgnoreCase);
        if (!taken.Contains(wanted))
        {
            return wanted;
        }

        // "Dashboard 2" taken counts on to "Dashboard 3", not "Dashboard 2 2".
        var root = wanted;
        var space = wanted.LastIndexOf(' ');
        if (space > 0 && wanted[(space + 1)..].All(char.IsAsciiDigit))
        {
            root = wanted[..space];
        }

        for (var n = 2; ; n++)
        {
            var suffix = " " + n;
            var stem = root.Length + suffix.Length > MaxNameLength ? root[..(MaxNameLength - suffix.Length)].TrimEnd() : root;
            var candidate = stem + suffix;
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }
}
