using System.Globalization;
using System.Text.Json;

namespace DesktopNMS.Core.Demo;

/// <summary>The example network's port groups (#207). Changes are kept until the demo ends.</summary>
internal sealed partial class DemoFleet
{
    private sealed record ExamplePortGroup(int Id, string Name, string Description, int[] Ports);

    /// <summary>Guards the list: requests can overlap. Each group is replaced whole.</summary>
    private readonly object _portGroupsLock = new();
    private readonly List<ExamplePortGroup> _portGroups = new();

    private void AddPortGroups()
    {
        void Add(string name, string description, params (string Device, string Port)[] ports)
            => _portGroups.Add(new ExamplePortGroup(_portGroups.Count + 1, name, description, ports.Select(p => PortOf(Device(p.Device), p.Port)!.Id).ToArray()));

        Add("Uplinks", "Every switch's way out", ("core-sw-01", "Te1/1/1"), ("core-sw-02", "Te1/1/1"), ("dist-sw-01", "Te1/1/1"), ("dist-sw-01", "Te1/1/2"), ("dist-sw-02", "Te1/1/1"), ("dist-sw-02", "Te1/1/2"), ("leeds-sw-01", "1/1/49"), ("bristol-sw-01", "sfp-sfpplus1"));
        Add("WAN circuits", "Transit and the links between sites", ("edge-rtr-01", "xe-0/0/0"), ("edge-rtr-01", "xe-0/0/1"), ("edge-rtr-01", "xe-0/0/2"), ("edge-rtr-01", "xe-0/0/3"), ("bristol-rtr-01", "sfp-sfpplus1"));
        Add("Servers", "Hypervisors, storage and monitoring", ("esx-01", "vmnic0"), ("esx-01", "vmnic1"), ("esx-02", "vmnic0"), ("esx-02", "vmnic1"), ("nas-01", "eth0"), ("nas-01", "eth1"), ("mon-01", "eth0"));
        Add("Firewall inside", "", ("edge-fw-01", "ix1"), ("edge-fw-01", "ix2"), ("edge-fw-01", "igc0"));
        Add("Guest Wi-Fi", "Ports to add when the new access points arrive");
    }

    private DemoResponse PortGroupList()
    {
        lock (_portGroupsLock)
        {
            return _portGroups.Count > 0
                ? Collection("groups", _portGroups.Select(g => new { id = g.Id, name = g.Name, desc = g.Description }))
                : Fail(404, "No port groups found");
        }
    }

    private DemoResponse PortGroupPorts(string idOrName, bool full)
    {
        ExamplePortGroup? group;
        lock (_portGroupsLock)
        {
            group = FindPortGroup(idOrName);
        }

        if (group is null)
        {
            return Fail(404, "Port group not found");
        }

        var ports = PortsIn(group.Ports);
        return ports.Count > 0
            ? Collection("ports", ports.Select(p => full ? PortJson(p) : new { port_id = p.Id }))
            : Fail(404, "No ports found in group " + idOrName);
    }

    /// <summary>Several ports' traffic together, ending at their rates now.</summary>
    private DemoChart PortsTraffic(string ids, int width, int height)
    {
        var ports = PortsIn(ids.Split(',').Select(id => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray());
        var total = ports.Sum(p => p.Speed * p.Load) / 1e9;

        // The load only counts when there's no traffic: this one draws a flat line at nothing.
        return _graphs.Traffic(width, height, Seed(ids), -0.25 / 0.6, (total, total * 0.42));
    }

    private static int Size(IReadOnlyDictionary<string, string> query, string name, int fallback)
        => query.TryGetValue(name, out var size) ? int.Parse(size, CultureInfo.InvariantCulture) : fallback;

    private List<ExamplePort> PortsIn(int[] ids)
    {
        var wanted = ids.ToHashSet();
        return _ports.Where(p => wanted.Contains(p.Id)).ToList();
    }

    /// <summary>A name of digits is read as an id, as LibreNMS reads it.</summary>
    private ExamplePortGroup? FindPortGroup(string idOrName) => idOrName.All(char.IsAsciiDigit)
        ? _portGroups.FirstOrDefault(g => g.Id.ToString(CultureInfo.InvariantCulture) == idOrName)
        : _portGroups.FirstOrDefault(g => string.Equals(g.Name, idOrName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The writes LibreNMS has for port groups, with its own answers; null for another, which is accepted and forgotten.</summary>
    private DemoResponse? WritePortGroup(string method, string[] parts, string body)
    {
        if (method != "POST" || !(parts.Length == 1 || (parts.Length == 3 && parts[2] is "assign" or "remove")))
        {
            return null;
        }

        JsonElement sent;
        try
        {
            sent = JsonSerializer.Deserialize<JsonElement>(body.Length > 0 ? body : "{}");
        }
        catch (JsonException)
        {
            return Fail(400, "We couldn't parse the provided json. Syntax error");
        }

        string? Text(string name) => sent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        lock (_portGroupsLock)
        {
            if (parts.Length == 1)
            {
                if (Text("name") is not { Length: > 0 } name)
                {
                    return Invalid("name", "The name field is required.");
                }

                if (_portGroups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    return Invalid("name", "The name has already been taken.");
                }

                var id = _portGroups.Count + 1;
                _portGroups.Add(new ExamplePortGroup(id, name, Text("desc") ?? string.Empty, []));
                return Ok(new() { ["id"] = id, ["message"] = $"Port group {name} created" }) with { Status = 201 };
            }

            if (FindPortGroup(parts[1]) is not { } group)
            {
                return Fail(404, $"Port Group ID {parts[1]} not found");
            }

            if (!sent.TryGetProperty("port_ids", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return Invalid("port_ids", "The port ids field is required.");
            }

            var ports = list.EnumerateArray().Select(p => p.GetInt32()).ToArray();
            var adding = parts[2] == "assign";

            // The table has one row per port and group, so LibreNMS fails on a port that's already there, or unknown.
            if (adding && (group.Ports.Intersect(ports).Any() || ports.Any(id => _ports.All(p => p.Id != id))))
            {
                return Fail(500, "Server Error");
            }

            _portGroups[_portGroups.IndexOf(group)] = group with { Ports = (adding ? group.Ports.Union(ports) : group.Ports.Except(ports)).ToArray() };
            return Ok(new() { [$"Port Ids {string.Join(", ", ports)} have been {(adding ? "added to" : "removed from")} Port Group Id {group.Id}"] = 200 });
        }
    }
}
