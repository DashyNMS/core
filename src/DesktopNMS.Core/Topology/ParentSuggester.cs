using System.Net;
using System.Net.Sockets;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Topology;

/// <summary>How sure <see cref="ParentSuggester"/> is.</summary>
public enum SuggestionConfidence
{
    /// <summary>A guess from where the device is, or one of several that fit equally well.</summary>
    Low,

    /// <summary>Several linked devices would do, and the location or subnet picked one.</summary>
    Medium,

    /// <summary>The only linked device that is closer to a root.</summary>
    High,
}

/// <summary>What a suggestion rests on.</summary>
[Flags]
public enum SuggestionReasons
{
    None = 0,

    /// <summary>LibreNMS sees a link between the two.</summary>
    Linked = 1,
    SameLocation = 2,
    SameSubnet = 4,
}

/// <summary>A parent worked out for one device. The app words the reason, in its own language.</summary>
public sealed record ParentSuggestion
{
    public required int DeviceId { get; init; }

    public required int ParentId { get; init; }

    public required SuggestionConfidence Confidence { get; init; }

    public required SuggestionReasons Reasons { get; init; }

    /// <summary>The parent's port the device is seen on, when a link says so.</summary>
    public string? ParentPort { get; init; }

    /// <summary>The device's own port towards the parent, when a link says so.</summary>
    public string? DevicePort { get; init; }

    /// <summary>The other devices that would do as well, or nearly: for a device with two uplinks, the second.</summary>
    public IReadOnlyList<int> Alternatives { get; init; } = [];

    /// <summary>The parents set now. Applying the suggestion replaces them, so ask first when there are any.</summary>
    public IReadOnlyList<int> CurrentParentIds { get; init; } = [];

    public bool ReplacesExisting => CurrentParentIds.Count > 0;
}

/// <param name="Suggestions">Only devices whose parent would change, in device id order.</param>
/// <param name="Unmatched">Devices with no parent that nothing could be suggested for.</param>
public sealed record ParentSuggestions(IReadOnlyList<ParentSuggestion> Suggestions, IReadOnlyList<int> Unmatched);

/// <summary>
/// Works out what each device depends on from the links LibreNMS discovered
/// (desktop#307): walking outwards from the devices the user calls roots, a
/// device's parent is the one it's linked to that is a step closer.
/// </summary>
public static class ParentSuggester
{
    /// <summary>
    /// The device linked to the most others in each group of three or more
    /// linked devices, and any that tie with it: a starting point for the user
    /// to correct. Empty when there are no links.
    /// </summary>
    public static IReadOnlyList<int> SuggestRoots(IEnumerable<Device> devices, IEnumerable<NetworkLink> links)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(links);

        var neighbours = NeighboursOf(Graph(devices.Where(d => !d.Disabled), links, null));
        var seen = new HashSet<int>();
        var roots = new List<int>();
        foreach (var start in neighbours.Keys.Order())
        {
            if (!seen.Add(start))
            {
                continue;
            }

            var group = new List<int> { start };
            for (var i = 0; i < group.Count; i++)
            {
                group.AddRange(neighbours[group[i]].Keys.Where(seen.Add));
            }

            if (group.Count >= 3)
            {
                var most = group.Max(id => neighbours[id].Count);
                roots.AddRange(group.Where(id => neighbours[id].Count == most));
            }
        }

        roots.Sort();
        return roots;
    }

    /// <summary>
    /// A parent for every device the walk or its location can place. Roots,
    /// disabled devices and links LibreNMS no longer sees are left out, and so
    /// is any device that already has the suggested parent, or one that would
    /// do as well. A guess with no link behind it is never made about a device
    /// that has a parent, and nothing is suggested when a device's parents
    /// weren't reported. Applying every suggestion never makes a loop.
    /// </summary>
    /// <param name="devices">The device list, with each one's <see cref="Device.ParentIds"/>.</param>
    /// <param name="links">LibreNMS's fleet-wide link list.</param>
    /// <param name="rootIds">The devices everything else hangs off.</param>
    /// <param name="portNames">Port names by id, as for <see cref="NetworkTopology.Build"/>.</param>
    public static ParentSuggestions Suggest(
        IEnumerable<Device> devices,
        IEnumerable<NetworkLink> links,
        IEnumerable<int> rootIds,
        IReadOnlyDictionary<int, string>? portNames = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(rootIds);

        var all = devices.ToList();
        var byId = new Dictionary<int, Device>();
        foreach (var device in all.Where(d => !d.Disabled))
        {
            byId[device.DeviceId] = device;
        }

        var neighbours = NeighboursOf(Graph(byId.Values, links, portNames));
        var roots = rootIds.Where(byId.ContainsKey).ToHashSet();
        var steps = StepsFrom(roots, neighbours);

        // Something that carries others: a device with a single link is an
        // endpoint, and nothing should hang off it on a guess.
        var carriers = steps.Keys
            .Where(id => roots.Contains(id) || (neighbours.TryGetValue(id, out var links) && links.Count > 1))
            .Select(id => byId[id])
            .ToList();

        // By location and by subnet, so placing an unlinked device doesn't
        // compare it with every other one.
        var byLocation = carriers.Where(d => LocationKey(d) is not null).ToLookup(d => LocationKey(d)!);
        var bySubnet = carriers.Where(d => SubnetKey(d) is not null).ToLookup(d => SubnetKey(d)!);

        // What hangs off each device: set already, or suggested so far. Neither
        // may end up above the device, or applying the lot would make a loop.
        // Disabled devices count here: a loop can run through one.
        var children = new Dictionary<int, HashSet<int>>();
        void Attach(int child, int parent)
        {
            if (!children.TryGetValue(parent, out var known))
            {
                children[parent] = known = new HashSet<int>();
            }

            known.Add(child);
        }

        foreach (var device in all)
        {
            foreach (var parent in device.ParentIds ?? [])
            {
                Attach(device.DeviceId, parent);
            }
        }

        var suggestions = new List<ParentSuggestion>();
        var unmatched = new List<int>();
        foreach (var device in byId.Values.Where(d => !roots.Contains(d.DeviceId)).OrderBy(d => d.DeviceId))
        {
            // Not reported isn't none: a suggestion could replace a parent nobody was shown.
            if (device.ParentIds is not { } current)
            {
                continue;
            }

            var linked = steps.TryGetValue(device.DeviceId, out var step);
            if (!linked && current.Count > 0)
            {
                continue;
            }

            var candidates = linked
                ? neighbours[device.DeviceId].Keys.Where(id => steps[id] == step - 1).Select(id => byId[id])
                : (LocationKey(device) is { } location ? byLocation[location] : [])
                    .Union(SubnetKey(device) is { } subnet ? bySubnet[subnet] : []);

            var below = Below(device.DeviceId, children);
            var ranked = candidates
                .Where(c => !below.Contains(c.DeviceId))
                .Select(c => (Device: c, Reasons: Shared(device, c)))
                .OrderByDescending(c => Score(c.Reasons))
                .ThenByDescending(c => neighbours.GetValueOrDefault(c.Device.DeviceId)?.Count ?? 0)
                .ThenBy(c => c.Device.DeviceId)
                .ToList();

            if (ranked.Count == 0)
            {
                if (current.Count == 0)
                {
                    unmatched.Add(device.DeviceId);
                }

                continue;
            }

            if (ranked.Any(c => current.Contains(c.Device.DeviceId)))
            {
                continue;
            }

            var best = ranked[0];
            Attach(device.DeviceId, best.Device.DeviceId);
            var ports = linked ? neighbours[device.DeviceId][best.Device.DeviceId] : default;
            suggestions.Add(new ParentSuggestion
            {
                DeviceId = device.DeviceId,
                ParentId = best.Device.DeviceId,
                Reasons = best.Reasons | (linked ? SuggestionReasons.Linked : SuggestionReasons.None),
                Confidence = !linked ? SuggestionConfidence.Low
                    : ranked.Count == 1 ? SuggestionConfidence.High
                    : Score(best.Reasons) > Score(ranked[1].Reasons) ? SuggestionConfidence.Medium
                    : SuggestionConfidence.Low,
                ParentPort = ports.Theirs,
                DevicePort = ports.Own,
                Alternatives = ranked.Skip(1).Select(c => c.Device.DeviceId).ToList(),
                CurrentParentIds = current,
            });
        }

        return new ParentSuggestions(suggestions, unmatched);
    }

    /// <summary>The device and everything that hangs off it.</summary>
    private static HashSet<int> Below(int deviceId, Dictionary<int, HashSet<int>> children)
    {
        var below = new HashSet<int> { deviceId };
        var queue = new Queue<int>(below);
        while (queue.TryDequeue(out var id))
        {
            foreach (var child in children.GetValueOrDefault(id) ?? [])
            {
                if (below.Add(child))
                {
                    queue.Enqueue(child);
                }
            }
        }

        return below;
    }

    /// <summary>
    /// The /24 or /64 an address is in. LibreNMS's device list has no prefix
    /// lengths, and this only ever separates devices that already fit.
    /// </summary>
    private static string? SubnetKey(Device device)
    {
        if (!IPAddress.TryParse(device.Ip, out var ip))
        {
            return null;
        }

        var bytes = ip.GetAddressBytes();
        return Convert.ToHexString(bytes, 0, ip.AddressFamily == AddressFamily.InterNetwork ? 3 : 8);
    }

    private static string? LocationKey(Device device)
        => device.LocationId is > 0 ? "#" + device.LocationId
            : string.IsNullOrWhiteSpace(device.Location) ? null
            : device.Location.Trim().ToUpperInvariant();

    private static SuggestionReasons Shared(Device a, Device b)
        => (LocationKey(a) is { } location && location == LocationKey(b) ? SuggestionReasons.SameLocation : SuggestionReasons.None)
           | (SubnetKey(a) is { } subnet && subnet == SubnetKey(b) ? SuggestionReasons.SameSubnet : SuggestionReasons.None);

    /// <summary>A location someone set says more than two addresses that look alike.</summary>
    private static int Score(SuggestionReasons reasons)
        => (reasons.HasFlag(SuggestionReasons.SameLocation) ? 2 : 0) + (reasons.HasFlag(SuggestionReasons.SameSubnet) ? 1 : 0);

    private static TopologyGraph Graph(IEnumerable<Device> devices, IEnumerable<NetworkLink> links, IReadOnlyDictionary<int, string>? portNames)
        => NetworkTopology.Build(devices.Select(d => d.DeviceId), links.Where(l => l.Active), portNames);

    /// <summary>Each linked device's neighbours, with the port at either end.</summary>
    private static Dictionary<int, Dictionary<int, (string? Own, string? Theirs)>> NeighboursOf(TopologyGraph graph)
    {
        var neighbours = new Dictionary<int, Dictionary<int, (string? Own, string? Theirs)>>();
        foreach (var edge in graph.Edges)
        {
            var portA = edge.Connections.Select(c => c.PortA).FirstOrDefault(p => p is not null);
            var portB = edge.Connections.Select(c => c.PortB).FirstOrDefault(p => p is not null);
            Of(edge.DeviceA)[edge.DeviceB] = (portA, portB);
            Of(edge.DeviceB)[edge.DeviceA] = (portB, portA);
        }

        return neighbours;

        Dictionary<int, (string? Own, string? Theirs)> Of(int id)
            => neighbours.TryGetValue(id, out var known) ? known : neighbours[id] = new();
    }

    private static Dictionary<int, int> StepsFrom(IEnumerable<int> roots, Dictionary<int, Dictionary<int, (string? Own, string? Theirs)>> neighbours)
    {
        var steps = roots.ToDictionary(id => id, _ => 0);
        var queue = new Queue<int>(steps.Keys);
        while (queue.TryDequeue(out var id))
        {
            if (!neighbours.TryGetValue(id, out var next))
            {
                continue;
            }

            foreach (var other in next.Keys)
            {
                if (steps.TryAdd(other, steps[id] + 1))
                {
                    queue.Enqueue(other);
                }
            }
        }

        return steps;
    }
}
