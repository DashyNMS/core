using System.Globalization;
using System.Text.RegularExpressions;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Devices;

/// <summary>
/// One of a module's readings - transmit or receive power, bias current,
/// temperature, voltage - with the lane it measures when the module has
/// several.
/// </summary>
/// <param name="Lane">
/// The lane number from LibreNMS's description ("Lane 2 RX Power"), the only
/// place it records one; null for a single-lane module or a reading that
/// isn't per lane. It labels the row and never decides which module a
/// reading belongs to.
/// </param>
public sealed record TransceiverReading(Sensor Sensor, int? Lane);

/// <summary>A module with what it's joined to on the same device.</summary>
/// <param name="Port">The port <see cref="Transceiver.PortId"/> names, when the ports given include it.</param>
/// <param name="Inventory">The ENTITY-MIB inventory row for the same hardware, when there is exactly one - show it as this module rather than again on its own.</param>
/// <param name="Readings">In LibreNMS's order: by sensor class, then sensor. Empty when the module has no diagnostics, or its index is ambiguous.</param>
public sealed record TransceiverModule(Transceiver Transceiver, Port? Port, InventoryEntry? Inventory, IReadOnlyList<TransceiverReading> Readings)
{
    /// <summary>LibreNMS placed the module in a port that was found.</summary>
    public bool IsLinked => Port is not null;

    /// <summary>Lane numbers among the readings, in order; empty for a single-lane module.</summary>
    public IReadOnlyList<int> Lanes => Readings.Where(r => r.Lane is not null).Select(r => r.Lane!.Value).Distinct().Order().ToList();
}

/// <summary>A device's modules and the transceiver readings left over (see <see cref="TransceiverModules.Match"/>).</summary>
/// <param name="Unmatched">
/// Readings LibreNMS filed under a transceiver that no single module claims:
/// no index, an index no module has, or one several modules share. Kept so a
/// reading is never lost or pinned on the wrong module.
/// </param>
/// <param name="AmbiguousIndices">ENTITY-MIB indices more than one module reported; their readings are in <see cref="Unmatched"/>.</param>
public sealed record TransceiverMatch(
    IReadOnlyList<TransceiverModule> Modules,
    IReadOnlyList<TransceiverReading> Unmatched,
    IReadOnlySet<int> AmbiguousIndices)
{
    public static TransceiverMatch Empty { get; } = new(Array.Empty<TransceiverModule>(), Array.Empty<TransceiverReading>(), new HashSet<int>());

    /// <summary>
    /// The inventory row is one of these modules, so an app showing both can
    /// leave it out of the inventory rather than list the same hardware twice.
    /// </summary>
    public bool Covers(InventoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Modules.Any(m => m.Inventory is { } row && row.Index == entry.Index);
    }
}

/// <summary>
/// Joins a device's transceivers (#158) to their port, inventory row and
/// readings the way LibreNMS's own transceiver page does: a reading belongs
/// to a module when it is in the "transceiver" group on the same device with
/// the same ENTITY-MIB index. Nothing is matched by name - port and module
/// names differ by vendor, and a wrong guess would put one optic's light
/// levels on another.
/// </summary>
public static partial class TransceiverModules
{
    /// <summary>The LibreNMS sensor group transceiver readings are filed under.</summary>
    public const string SensorGroup = "transceiver";

    /// <summary>
    /// Matches one device's modules. <paramref name="sensors"/> can be the
    /// whole fleet's cached readings - only this device's transceiver group is
    /// used - so opening a device asks for its transceivers and nothing else.
    /// <paramref name="ports"/> and <paramref name="inventory"/> are optional;
    /// without them, modules keep their <see cref="Transceiver.PortId"/> but no link.
    /// </summary>
    public static TransceiverMatch Match(
        int deviceId,
        IEnumerable<Transceiver> transceivers,
        IEnumerable<Sensor> sensors,
        IEnumerable<Port>? ports = null,
        IEnumerable<InventoryEntry>? inventory = null)
    {
        ArgumentNullException.ThrowIfNull(transceivers);
        ArgumentNullException.ThrowIfNull(sensors);

        var modules = transceivers.Where(t => t is not null && t.DeviceId == deviceId).ToList();
        var readings = sensors
            .Where(s => s is not null && s.DeviceId == deviceId && s.IsTransceiverReading)
            .OrderBy(s => s.SensorClass, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.SensorId)
            .Select(s => new TransceiverReading(s, LaneOf(s)))
            .ToList();

        var ambiguous = modules
            .Where(t => t.EntityPhysicalIndex is not null)
            .GroupBy(t => t.EntityPhysicalIndex!.Value)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        var portById = (ports ?? Enumerable.Empty<Port>())
            .Where(p => p is not null && p.DeviceId == deviceId)
            .GroupBy(p => p.PortId)
            .ToDictionary(g => g.Key, g => g.First());

        // Only a row that is alone at its index can stand for a module.
        var inventoryByIndex = (inventory ?? Enumerable.Empty<InventoryEntry>())
            .Where(e => e is not null)
            .GroupBy(e => e.Index)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First());

        var claimed = new HashSet<TransceiverReading>();
        var result = new List<TransceiverModule>(modules.Count);
        foreach (var module in modules)
        {
            var index = module.EntityPhysicalIndex is { } i && !ambiguous.Contains(i) ? i : (int?)null;
            var own = index is null
                ? new List<TransceiverReading>()
                : readings.Where(r => r.Sensor.EntityPhysicalIndex == index).ToList();
            claimed.UnionWith(own);

            result.Add(new TransceiverModule(
                module,
                module.PortId is { } portId ? portById.GetValueOrDefault(portId) : null,
                index is { } at ? inventoryByIndex.GetValueOrDefault(at) : null,
                own));
        }

        return new TransceiverMatch(result, readings.Where(r => !claimed.Contains(r)).ToList(), ambiguous);
    }

    /// <summary>The "Lane n" LibreNMS writes into a per-lane reading's description, or null.</summary>
    public static int? LaneOf(Sensor sensor)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        return sensor.Description is { } text
               && LanePattern().Match(text) is { Success: true } match
               && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var lane)
            ? lane
            : null;
    }

    [GeneratedRegex(@"\bLane\s*(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LanePattern();
}
