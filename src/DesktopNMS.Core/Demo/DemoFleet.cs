using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// The example network demo mode shows, and the screenshots are taken of: four sites,
/// two dozen devices, their ports, sensors, neighbours, alerts and rules, and
/// optionally many more switches (<see cref="DemoFleetOptions"/>).
/// Example names and documentation addresses only (example.net, 192.0.2.0/24,
/// 198.51.100.0/24, 203.0.113.0/24, 2001:db8::/32) - never anything from a real network.
/// Answers just enough of LibreNMS's API, in its own shapes, for each screen
/// to fill; anything else gets an empty, successful envelope.
/// </summary>
internal sealed partial class DemoFleet
{
    /// <summary>The LibreNMS release this network answers as.</summary>
    public const string ServerVersion = "26.9.1";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>How long a rediscovery asked for in a demo takes to finish.</summary>
    internal static readonly TimeSpan DiscoveryTime = TimeSpan.FromSeconds(8);

    private readonly DateTime _now;
    private readonly TimeProvider _time;

    /// <summary>When each device was last asked to be rediscovered, so an app can show one finishing as LibreNMS reports it.</summary>
    private readonly ConcurrentDictionary<int, DateTime> _discoveries = new();
    private readonly DemoGraphs _graphs;
    private readonly DemoFleetOptions _options;
    private readonly List<ExampleDevice> _devices = new();
    private readonly List<ExamplePort> _ports = new();
    private readonly List<object> _links = new();
    private readonly List<object> _sensors = new();
    private readonly List<object> _alerts = new();
    private readonly List<object> _rules = new();
    private readonly List<object> _events = new();
    private readonly Dictionary<string, (int Id, double Lat, double Lng)> _locations = new();

    public DemoFleet(DemoFleetOptions options, TimeProvider time)
    {
        _options = options;
        _time = time;
        _now = time.GetUtcNow().UtcDateTime;
        _graphs = new DemoGraphs(time);
        AddLocations();
        AddDevices();
        AddLinks();
        AddSensors();
        AddWireless();
        AddRules();
        AddAlerts();
        AddEvents();
        AddEndpoints();
        AddRouting();

        // After the default network, so its ids, and the sensors and links made from them, stay as they are.
        AddScaledDevices();
        AddScaledActivity();
        AddParents();
        AddGroups();
        AddPortGroups();
    }

    /// <summary>The device the screenshots open Device Details on.</summary>
    public int FeaturedDeviceId => Device("core-sw-01").Id;

    public IReadOnlyList<(int Id, string Name)> PinnedDevices =>
        new[] { "core-sw-01", "core-sw-02", "edge-fw-01", "dist-sw-01", "dc-ups-1" }.Select(n => (Device(n).Id, n)).ToList();

    public IReadOnlyList<(int Id, string Name)> RecentlyViewed =>
        new[] { "core-sw-01", "ap-lobby-3", "dc-ups-1", "edge-fw-01", "esx-02" }.Select(n => (Device(n).Id, n)).ToList();

    /// <summary>Pinned sensors for the dashboard: (sensor id, device id, class, device, description).</summary>
    public List<(int SensorId, int DeviceId, string Class, string Device, string Description)> PinnedSensors { get; } = new();

    // ------------------------------------------------------------ Network Search (#57)

    /// <summary>
    /// Hosts LibreNMS doesn't monitor but routers and switches have seen, so
    /// Network Search has something to find: a display alone on an access
    /// port, a desk shared with a phone, and an address answering from two
    /// MACs. Each is learned on its access port and on the core uplinks it
    /// passes through, and resolved by the firewall. The forwarding table is
    /// 26.9-shaped, so VLANs go through internal ids and the VLAN table.
    /// </summary>
    private void AddEndpoints()
    {
        void Host(string ip, string mac, (string Device, string Port, int Vlan, int Macs)[] seen, string router = "edge-fw-01", string routerPort = "ix1")
        {
            _arp.Add(new { id = 7000 + _arp.Count, port_id = PortOf(Device(router), routerPort)!.Id, device_id = Device(router).Id, mac_address = mac, ipv4_address = ip, context_name = string.Empty });
            var age = 0;
            foreach (var (device, port, vlan, macs) in seen)
            {
                var d = Device(device);
                var p = PortOf(d, port)!;
                _macsOnPort[p.Id] = macs;
                _fdb.Add(new { ports_fdb_id = 8000 + _fdb.Count, port_id = p.Id, mac_address = mac, vlan_id = VlanId(d.Id, vlan), device_id = d.Id, created_at = Stamp(_now.AddDays(-12)), updated_at = Stamp(_now.AddMinutes(-(7 + age))) });
                age += 2;
            }
        }

        Host("192.0.2.117", "00005e005368", [("dist-sw-01", "Gi1/0/19", 20, 1), ("core-sw-01", "Te1/0/1", 20, 140), ("core-sw-02", "Te1/0/1", 20, 138)]);
        Host("192.0.2.118", "00005e005369", [("dist-sw-02", "Gi1/0/12", 30, 3), ("core-sw-01", "Te1/0/2", 30, 96)]);
        Host("192.0.2.200", "00005e005301", []);
        Host("192.0.2.200", "00005e005302", []);

        // The monitored devices on the DC1 network, as the firewall's ARP table has them.
        foreach (var d in _devices.Where(d => d.Ip.StartsWith("192.0.2.", StringComparison.Ordinal) && d.Name != "edge-fw-01"))
        {
            _arp.Add(new { id = 7000 + _arp.Count, port_id = PortOf(Device("edge-fw-01"), "ix1")!.Id, device_id = Device("edge-fw-01").Id, mac_address = "00005e0054" + d.Id.ToString("x2", CultureInfo.InvariantCulture), ipv4_address = d.Ip, context_name = string.Empty });
        }
    }

    private readonly List<object> _arp = new();
    private readonly List<object> _fdb = new();
    private readonly Dictionary<int, int> _macsOnPort = new();
    private readonly List<(int Id, int DeviceId, int Number, string Name)> _vlans = new();

    /// <summary>LibreNMS's internal VLAN row id for a device's VLAN - never the number itself.</summary>
    private int VlanId(int deviceId, int number)
    {
        var existing = _vlans.FirstOrDefault(v => v.DeviceId == deviceId && v.Number == number);
        if (existing.Id != 0)
        {
            return existing.Id;
        }

        var id = 900 + _vlans.Count + 1;
        _vlans.Add((id, deviceId, number, number switch { 20 => "Displays", 30 => "Voice", _ => "VLAN" + number.ToString(CultureInfo.InvariantCulture) }));
        return id;
    }

    private DemoResponse SearchRoute(string[] parts)
    {
        string Mac(object o) => (string)o.GetType().GetProperty("mac_address")!.GetValue(o)!;
        string Ip(object o) => (string)o.GetType().GetProperty("ipv4_address")!.GetValue(o)!;
        static string Hex(string text) => new string(text.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();

        if (parts[1] == "vlans")
        {
            return Collection("vlans", _vlans.Select(v => new { vlan_id = v.Id, device_id = v.DeviceId, vlan_vlan = v.Number, vlan_domain = 1, vlan_name = v.Name }));
        }

        if (parts[1] == "fdb")
        {
            var mac = Hex(parts[2]);
            var rows = _fdb.Where(f => Mac(f) == mac).ToList();
            if (rows.Count == 0)
            {
                return Fail(404, "Fdb entry does not exist");
            }

            return parts.Length >= 4 && parts[3] == "detail"
                ? Ok(new Dictionary<string, object?> { ["ports_fdb"] = Array.Empty<object>(), ["count"] = rows.Count, ["mac"] = parts[2], ["mac_oui"] = "ICANN, IANA Department" })
                : Collection("ports_fdb", rows);
        }

        // resources/ip/...
        switch (parts[2])
        {
            case "arp" when parts.Length >= 4:
                var q = parts[3];
                if (q == "all")
                {
                    return Collection("arp", _arp);
                }

                if (parts.Length >= 5 && int.TryParse(parts[4], out var prefix) && IPAddress.TryParse(q, out var network))
                {
                    // A prefix wider than the address family is LibreNMS's validation error, not every row.
                    var bits = network.GetAddressBytes().Length * 8;
                    return prefix < 0 || prefix > bits
                        ? Fail(422, "Invalid network prefix")
                        : Collection("arp", _arp.Where(a => InNetwork(Ip(a), network, prefix)));
                }

                return q.Contains(':')
                    ? Collection("arp", _arp.Where(a => Mac(a) == Hex(q)))
                    : Collection("arp", _arp.Where(a => Ip(a) == q));

            case "networks" when parts.Length == 4 && parts[3] == "ipv4":
                return Collection("ip_networks", Networks().Select(n => new { ipv4_network_id = n.Id, ipv4_network = n.Cidr, context_name = string.Empty }));

            case "networks" when parts.Length == 4:
                return Fail(404, "IPv6 Networks do not exist");

            case "networks" when parts.Length == 5 && parts[4] == "ip" && !Networks().Any(n => n.Id.ToString(CultureInfo.InvariantCulture) == parts[3]):
                return Fail(404, "IP network does not exist");

            case "networks" when parts.Length == 5 && parts[4] == "ip" && Networks().FirstOrDefault(n => n.Id.ToString(CultureInfo.InvariantCulture) == parts[3]) is { Cidr: not null } net:
                var (baseText, prefixText) = (net.Cidr.Split('/')[0], net.Cidr.Split('/')[1]);
                var members = _devices.Where(d => InNetwork(d.Ip, IPAddress.Parse(baseText), int.Parse(prefixText, CultureInfo.InvariantCulture)))
                    .Select(d => (Device: d, Port: d.Name == "edge-fw-01" ? PortOf(d, "ix1") : _ports.FirstOrDefault(p => p.DeviceId == d.Id)))
                    .Where(m => m.Port is not null)
                    .Select(m => new { ipv4_address_id = 6000 + m.Port!.Id, ipv4_address = m.Device.Ip, ipv4_prefixlen = 24, ipv4_network_id = net.Id, port_id = m.Port.Id, context_name = string.Empty });
                return Ok(new Dictionary<string, object?> { ["addresses"] = members.ToList() });

            default:
                return Ok(new(), unhandled: true);
        }
    }

    private static IEnumerable<(int Id, string Cidr)> Networks() =>
        [(1, "192.0.2.0/24"), (2, "198.51.100.0/24"), (3, "203.0.113.0/24")];

    private static bool InNetwork(string address, IPAddress network, int prefix)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != network.AddressFamily)
        {
            return false;
        }

        var a = ip.GetAddressBytes();
        var n = network.GetAddressBytes();
        for (var i = 0; i < a.Length; i++)
        {
            var bits = Math.Clamp(prefix - (i * 8), 0, 8);
            var mask = (byte)(0xFF << (8 - bits));
            if ((a[i] & mask) != (n[i] & mask))
            {
                return false;
            }
        }

        return true;
    }

    private DemoResponse PortRoute(string[] parts, IReadOnlyDictionary<string, string> query)
    {
        if (parts[1] == "mac" && parts.Length >= 3)
        {
            var mac = new string(parts[2].Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
            var portIds = _fdb.Where(f => (string)f.GetType().GetProperty("mac_address")!.GetValue(f)! == mac).Select(f => Prop(f, "port_id")).ToHashSet();
            if (portIds.Count == 0)
            {
                return Fail(404, "mac not found");
            }

            return Collection("ports", _ports.Where(p => portIds.Contains(p.Id))
                .Select(p => (Port: p, Count: _macsOnPort.GetValueOrDefault(p.Id, 1)))
                .OrderBy(x => x.Count)
                .Select(x =>
                {
                    // LibreNMS sends the whole port, with its MAC count added.
                    var port = PortJson(x.Port);
                    var row = port.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(port));
                    row["fdb_entries_count"] = x.Count;
                    return (object)row;
                }));
        }

        if (!int.TryParse(parts[1], out var id))
        {
            return Collection("ports", _ports.Select(PortJson));
        }

        var match = _ports.Where(p => p.Id == id).ToList();

        // with=statistics adds the port's ports_statistics row, as 26.12 does,
        // which answers a port that doesn't exist with an empty list (checked live).
        if (query.TryGetValue("with", out var with) && with == "statistics")
        {
            return Ok(new Dictionary<string, object?> { ["port"] = match.Select(p => (object)WithStatistics(p)).ToList() });
        }

        return match.Count == 0
            ? Fail(404, "Port does not exist")
            : Ok(new Dictionary<string, object?> { ["port"] = match.Select(PortJson).ToList() });
    }

    /// <summary>
    /// A port with its statistics (#159, #174): discard totals that grow with
    /// its traffic, a few dropped inbound each poll on a port that's erroring
    /// too, and broadcast and multicast at a steady trickle.
    /// </summary>
    private Dictionary<string, object?> WithStatistics(ExamplePort p)
    {
        var port = PortJson(p);
        var row = port.GetType().GetProperties().ToDictionary(x => x.Name, x => x.GetValue(port));
        var inDelta = p.Up && p.Errors > 0 ? 42L : 0L;
        var inTotal = (ulong)(p.Load * 1_000_000) + (ulong)p.Id * 17UL;
        var outTotal = (ulong)p.Id * 3UL;
        row["statistics"] = new[]
        {
            new Dictionary<string, object?>
            {
                ["port_id"] = p.Id,
                ["ifInDiscards"] = inTotal,
                ["ifInDiscards_prev"] = inTotal - (ulong)inDelta,
                ["ifInDiscards_delta"] = inDelta,
                ["ifInDiscards_rate"] = inDelta / 300,
                ["ifOutDiscards"] = outTotal,
                ["ifOutDiscards_prev"] = outTotal,
                ["ifOutDiscards_delta"] = 0L,
                ["ifOutDiscards_rate"] = 0L,
                ["ifInBroadcastPkts"] = inTotal * 3 + 10_000,
                ["ifInBroadcastPkts_prev"] = inTotal * 3 + 10_000 - 600,
                ["ifInBroadcastPkts_delta"] = 600L,
                ["ifInBroadcastPkts_rate"] = 2L,
                ["ifOutBroadcastPkts"] = outTotal * 5 + 10_000,
                ["ifOutBroadcastPkts_prev"] = outTotal * 5 + 10_000 - 300,
                ["ifOutBroadcastPkts_delta"] = 300L,
                ["ifOutBroadcastPkts_rate"] = 1L,
                ["ifInMulticastPkts"] = inTotal * 7 + 10_000,
                ["ifInMulticastPkts_prev"] = inTotal * 7 + 10_000 - 4_500,
                ["ifInMulticastPkts_delta"] = 4_500L,
                ["ifInMulticastPkts_rate"] = 15L,
                ["ifOutMulticastPkts"] = outTotal * 2 + 10_000,
                ["ifOutMulticastPkts_prev"] = outTotal * 2 + 10_000 - 900,
                ["ifOutMulticastPkts_delta"] = 900L,
                ["ifOutMulticastPkts_rate"] = 3L,
            },
        };
        return row;
    }

    // ------------------------------------------------------------ requests

    public DemoResponse Handle(string method, string target, string body)
    {
        var (path, query) = Split(target);
        if (path.StartsWith("/" + Api.UnimusConnection.ApiPathSegment + "/", StringComparison.Ordinal))
        {
            return UnimusRoute(method, path["/api/v2/".Length..], query);
        }

        if (!path.StartsWith("/api/v0/", StringComparison.Ordinal))
        {
            return Fail(404, "Not found");
        }

        var parts = path["/api/v0/".Length..].Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();

        // Writes: accepted and forgotten, but for a device's parents, device and port groups, port descriptions, maintenance and acknowledgements (see DemoFleet.Parents, DemoFleet.Groups, DemoFleet.PortGroups, DemoFleet.PortDescriptions, DemoFleet.Maintenance and DemoFleet.Acknowledgements).
        if (method != "GET")
        {
            if (parts.Length == 3 && parts[0] == "devices" && parts[2] == "parents")
            {
                return WriteParents(method, parts[1], body);
            }

            if (method == "POST" && parts.Length == 3 && parts[2] == "maintenance" && ScheduleMaintenance(parts[0], parts[1], body) is { } scheduled)
            {
                return scheduled;
            }

            if (method == "PUT" && parts[0] == "alerts" && WriteAcknowledgement(parts, body) is { } acknowledged)
            {
                return acknowledged;
            }

            if (parts[0] == "devicegroups" && WriteGroup(method, parts, body) is { } group)
            {
                return group;
            }

            if (method == "PATCH" && parts.Length == 3 && parts[0] == "ports" && parts[2] == "description")
            {
                return WriteDescription(parts[1], body);
            }

            if (parts[0] == "port_groups" && WritePortGroup(method, parts, body) is { } portGroup)
            {
                return portGroup;
            }

            return Ok(new Dictionary<string, object?> { ["message"] = "ok" });
        }

        if (parts.Length == 0)
        {
            return Ok(new());
        }

        if (RoutingRoute(parts, query) is { } routing)
        {
            return routing;
        }

        switch (parts[0])
        {
            // This fleet models LibreNMS 26.9. A successful empty response
            // would tell Core that the 26.10 /faults endpoint exists, so it
            // would never request the example alerts from /alerts.
            case "faults":
                return Fail(404, "Route does not exist");

            case "system":
                return Collection("system", new[]
                {
                    new
                    {
                        local_ver = ServerVersion,
                        local_sha = "4f2c9a1b7e",
                        local_date = "1759320000",
                        local_branch = "master",
                        db_schema = "2026_09_12_101500",
                        php_ver = "8.3.12",
                        python_ver = "3.12.6",
                        database_ver = "MariaDB 11.4.3",
                        rrdtool_ver = "1.8.0",
                        netsnmp_ver = "NET-SNMP 5.9.4",
                    },
                });

            case "resources" when parts.Length >= 3 && parts[1] is "ip" or "fdb":
            case "resources" when parts.Length == 2 && parts[1] == "vlans":
                return SearchRoute(parts);

            case "ports" when parts.Length == 3 && parts[2] == "description":
                return ReadDescription(parts[1]);

            case "ports" when parts.Length >= 2:
                return PortRoute(parts, query);

            case "devices" when parts.Length == 1 && query.TryGetValue("type", out var by) && by == "device_id":
                return Collection("devices", _devices.Where(d => query.TryGetValue("query", out var wanted) && d.Id.ToString(CultureInfo.InvariantCulture) == wanted).Select(DeviceJson));

            case "devices" when parts.Length == 1:
                return Collection("devices", _devices.Select(DeviceJson));

            case "devices" when parts.Length >= 2:
                return DeviceRoute(parts, query);

            case "ports":
                return Collection("ports", _ports.Select(PortJson));

            case "alerts" when parts.Length == 1:
                var states = query.TryGetValue("state", out var s)
                    ? s.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToHashSet()
                    : new HashSet<int> { 1, 2 };
                return Collection("alerts", CurrentAlerts().Where(a => states.Contains(a["state"]!.GetValue<int>()) || states.Contains(-1)));

            case "alerts":
                return Collection("alerts", CurrentAlerts().Where(a => a["id"]!.GetValue<int>().ToString(CultureInfo.InvariantCulture) == parts[1]));

            case "rules" when parts.Length == 1:
                return Collection("rules", _rules);

            case "rules":
                return Collection("rules", _rules.Where(r => IdOf(r).ToString(CultureInfo.InvariantCulture) == parts[1]));

            case "alert_templates":
                return Collection("alert_templates", new[]
                {
                    new { id = 1, name = "Default Alert Template", template = "{{ $alert->title }}\nSeverity: {{ $alert->severity }}", title = (string?)null, title_rec = (string?)null, alert_rules = Array.Empty<int>() },
                    new { id = 2, name = "Concise for chat", template = "{{ $alert->hostname }}: {{ $alert->name }}", title = (string?)"{{ $alert->hostname }} - {{ $alert->name }}", title_rec = (string?)null, alert_rules = new[] { 1 } },
                });

            case "devicegroups" when parts.Length == 1:
                return GroupList(_ => true);

            case "devicegroups":
                return GroupMembers(parts[1]);

            case "port_groups" when parts.Length == 1:
                return PortGroupList();

            case "port_groups" when parts.Length == 2:
                return PortGroupPorts(parts[1], query.TryGetValue("full", out var full) && full is not ("" or "0"));

            case "portgroups" when parts.Length == 4 && parts[1] == "multiport" && parts[2] == "bits":
                return Graph(PortsTraffic(parts[3], Size(query, "width", 600), Size(query, "height", 200)), query, legend: !(query.TryGetValue("legend", out var portsLegend) && portsLegend == "no"));

            case "resources" when parts.Length >= 2:
                return parts[1] switch
                {
                    "sensors" => Collection("sensors", _sensors),
                    "links" => Collection("links", _links),
                    "locations" => Collection("locations", _locations.Select(l => new { id = l.Value.Id, location = l.Key, lat = l.Value.Lat, lng = l.Value.Lng, fixed_coordinates = true })),
                    _ => Ok(new()),
                };

            case "poller_group" when parts.Length == 1:
                return Collection("get_poller_group", PollerGroups());

            case "pollers" when parts.Length == 1:
                return Collection("pollers", Pollers());

            case "pollers" when parts.Length == 2 && parts[1] == "log":
                return Collection("log", PollerLog(query.TryGetValue("unpolled", out var unpolled) && unpolled is not ("" or "0")));

            case "logs" when parts.Length >= 2 && parts[1] == "eventlog":
                var forDevice = parts.Length >= 3 ? parts[2] : null;
                return Collection("logs", _events.Where(e => forDevice is null || HostOf(e) == forDevice || DeviceIdOf(e).ToString(CultureInfo.InvariantCulture) == forDevice));

            default:
                return Ok(new(), unhandled: true);
        }
    }

    private DemoResponse DeviceRoute(string[] parts, IReadOnlyDictionary<string, string> query)
    {
        // By id, name or the hostname the device list gives, as LibreNMS accepts each.
        var device = _devices.FirstOrDefault(d => d.Id.ToString(CultureInfo.InvariantCulture) == parts[1] || d.Name == parts[1] || d.Name + ".example.net" == parts[1]);
        if (device is null)
        {
            return Fail(404, "Device does not exist");
        }

        if (parts.Length == 2)
        {
            // LibreNMS gives the parents in the list and leaves them out here (#219).
            var json = DeviceJson(device);
            return Collection("devices", new[]
            {
                json.GetType().GetProperties()
                    .Where(p => !p.Name.StartsWith("dependency_parent_", StringComparison.Ordinal))
                    .ToDictionary(p => p.Name, p => p.GetValue(json)),
            });
        }

        var width = query.TryGetValue("width", out var w) ? int.Parse(w, CultureInfo.InvariantCulture) : 600;
        var height = query.TryGetValue("height", out var h) ? int.Parse(h, CultureInfo.InvariantCulture) : 200;

        switch (parts[2])
        {
            case "discover":
                _discoveries[device.Id] = _time.GetUtcNow().UtcDateTime;
                return Ok(new() { ["result"] = new { status = 0, message = "Device will be rediscovered" } });

            // No example switch keeps per-port PoE, as most real ones don't (#159).
            case "ports" when parts.Length >= 5 && parts[4] == Graphs.GraphSeriesNames.PortPoeGraph:
                return Fail(500, "No Data files");

            case "ports" when parts.Length >= 5:
                return Graph(_graphs.Traffic(width, height, Seed(device.Name + parts[3]), PortOf(device, parts[3])?.Load ?? 0.3), query);

            case "ports":
                return Collection("ports", _ports.Where(p => p.DeviceId == device.Id).Select(PortJson));

            case "transceivers":
                return Collection("transceivers", Transceivers(device));

            case "links":
                return Collection("links", _links.Where(l => LocalDeviceOf(l) == device.Id));

            case "graphs" when parts.Length >= 6:
                // One sensor's own graph: devices/{id}/graphs/health/{graph}/{sensor}.
                var one = SensorsOf(device).Where(s => Prop(s, "sensor_id").ToString(CultureInfo.InvariantCulture) == parts[5]).ToList();
                return Graph(_graphs.Sensors(width, height, Seed(device.Name + parts[5]), one.Select(s => (Descr(s), Current(s))).ToList()), query, legend: !(query.TryGetValue("legend", out var oneLegend) && oneLegend == "no"));

            case "graphs":
                return Collection("graphs", new[]
                {
                    new { name = "device_bits", desc = "Traffic" },
                    new { name = "device_processor", desc = "Processors" },
                    new { name = "device_mempool", desc = "Memory pools" },
                    new { name = "device_icmp_perf", desc = "Ping response" },
                    new { name = "device_poller_perf", desc = "Poller time" },
                    new { name = "device_uptime", desc = "Uptime" },
                });

            case "health" when parts.Length == 3:
                return Collection("graphs", new[]
                {
                    new { name = "device_processor", desc = "Processors" },
                    new { name = "device_mempool", desc = "Memory pools" },
                    new { name = "device_storage", desc = "Storage" },
                    new { name = "device_temperature", desc = "Temperature" },
                    new { name = "device_fanspeed", desc = "Fan speed" },
                });

            case "health" when parts.Length == 4:
                return Collection("graphs", parts[3] switch
                {
                    "processor" => new object[] { new { sensor_id = device.Id * 10 + 1 } },
                    "mempool" => new object[] { new { sensor_id = device.Id * 10 + 2 } },
                    "storage" => new object[] { new { sensor_id = device.Id * 10 + 3 }, new { sensor_id = device.Id * 10 + 4 } },
                    _ => Array.Empty<object>(),
                });

            case "health" when parts.Length == 5:
                return Collection("graphs", HealthDetail(device, parts[3], parts[4]));

            case "availability":
                return Collection("availability", new[]
                {
                    new { duration = 86400, availability_perc = device.Up ? 100.0 : 97.9 },
                    new { duration = 604800, availability_perc = device.Up ? 99.998 : 99.61 },
                    new { duration = 2592000, availability_perc = device.Up ? 99.991 : 99.82 },
                    new { duration = 31536000, availability_perc = device.Up ? 99.97 : 99.88 },
                });

            case "groups":
                return Collection("groups", Array.Empty<object>());

            case "maintenance":
                return Ok(new Dictionary<string, object?> { ["is_under_maintenance"] = IsUnderMaintenance(device) });

            case "wireless-sensors" when WirelessSensors(device).ToList() is { Count: > 0 } readings:
                return Collection("wireless_sensors", readings);

            case "wireless" when parts.Length == 3:
                return Collection("graphs", WirelessGraphs(device));

            case var other when !query.ContainsKey("from"):
                // A list this demo has nothing for: ARP, VLANs, a device without a radio, ...
                return Ok(new(), unhandled: !other.Equals("wireless-sensors", StringComparison.Ordinal));

            case var wirelessGraph when WirelessLines(device, wirelessGraph) is { Count: > 0 } lines:
                return Graph(
                    _graphs.Sensors(width, height, Seed(device.Name + wirelessGraph), lines),
                    query,
                    legend: !(query.TryGetValue("legend", out var wirelessLegend) && wirelessLegend == "no"));

            case var sensorGraph when sensorGraph.StartsWith("device_", StringComparison.Ordinal)
                                      && SensorsOf(device, sensorGraph["device_".Length..]) is { Count: > 0 } classSensors:
                // A sensor class's graph: a line per sensor, by description, as LibreNMS draws it.
                return Graph(
                    _graphs.Sensors(width, height, Seed(device.Name + sensorGraph), classSensors.Select(s => (Descr(s), Current(s))).ToList()),
                    query,
                    legend: !(query.TryGetValue("legend", out var sensorLegend) && sensorLegend == "no"));

            default:
                // Anything else under a device, asked for a time range, is a graph, by name.
                return Graph(parts[2] switch
                {
                    "device_bits" => _graphs.Traffic(width, height, Seed(device.Name), device.Load, TrafficNow(device)),
                    "device_processor" => _graphs.Percent(width, height, Seed(device.Name + "cpu"), device.Cpu),
                    "device_mempool" => _graphs.Percent(width, height, Seed(device.Name + "mem"), device.Memory),
                    "device_icmp_perf" => _graphs.Latency(width, height, Seed(device.Name + "ping")),
                    _ => _graphs.Percent(width, height, Seed(device.Name + parts[2]), 0.4),
                }, query, legend: !(query.TryGetValue("legend", out var noLegend) && noLegend == "no"));
        }
    }

    private object[] HealthDetail(ExampleDevice device, string type, string id) => type switch
    {
        "processor" => new object[] { new { processor_id = int.Parse(id, CultureInfo.InvariantCulture), device_id = device.Id, processor_descr = "CPU", processor_usage = Math.Round(device.Cpu * 100), processor_perc_warn = 75 } },
        "mempool" => new object[] { new { mempool_id = int.Parse(id, CultureInfo.InvariantCulture), device_id = device.Id, mempool_descr = "System memory", mempool_perc = Math.Round(device.Memory * 100), mempool_perc_warn = 90, mempool_used = (long)(device.Memory * 17_179_869_184), mempool_free = (long)((1 - device.Memory) * 17_179_869_184), mempool_total = 17_179_869_184L } },
        "storage" => id.EndsWith('3')
            ? new object[] { new { storage_id = int.Parse(id, CultureInfo.InvariantCulture), device_id = device.Id, storage_descr = "bootflash:", storage_perc = 38, storage_perc_warn = 80, storage_used = 4_080_218_931L, storage_free = 6_657_199_309L, storage_size = 10_737_418_240L } }
            : new object[] { new { storage_id = int.Parse(id, CultureInfo.InvariantCulture), device_id = device.Id, storage_descr = "flash:", storage_perc = 61, storage_perc_warn = 80, storage_used = 1_310_720_000L, storage_free = 837_763_072L, storage_size = 2_148_483_072L } },
        _ => Array.Empty<object>(),
    };

    // ------------------------------------------------------------ the fleet

    private void AddLocations()
    {
        _locations["DC1, London"] = (1, 51.5079, -0.0877);
        _locations["DC2, Manchester"] = (2, 53.4794, -2.2453);
        _locations["Office, Leeds"] = (3, 53.7997, -1.5492);
        _locations["Branch, Bristol"] = (4, 51.4545, -2.5879);
    }

    private void AddDevices()
    {
        void Add(string name, string ip, string os, string hardware, string version, string type, string location, double load, double cpu, double memory, bool up = true, bool disabled = false, string? serial = null)
            => _devices.Add(new ExampleDevice(_devices.Count + 1, name, ip, os, hardware, version, type, location, load, cpu, memory, up, disabled, serial ?? "FOC" + (2600 + _devices.Count * 37).ToString(CultureInfo.InvariantCulture) + "X1AB"));

        Add("core-sw-01", "192.0.2.10", "iosxe", "C9500-24Y4C", "17.12.3", "network", "DC1, London", 0.62, 0.18, 0.41);
        Add("core-sw-02", "192.0.2.11", "iosxe", "C9500-24Y4C", "17.12.3", "network", "DC1, London", 0.55, 0.22, 0.43);
        Add("dist-sw-01", "192.0.2.20", "iosxe", "C9300-48P", "17.9.5", "network", "DC1, London", 0.34, 0.12, 0.36);
        Add("dist-sw-02", "192.0.2.21", "iosxe", "C9300-48P", "17.9.5", "network", "DC1, London", 0.81, 0.14, 0.38);
        Add("edge-fw-01", "192.0.2.1", "pfsense", "Netgate 8200", "24.03", "firewall", "DC1, London", 0.47, 0.31, 0.52);
        Add("edge-rtr-01", "192.0.2.2", "junos", "MX204", "23.4R2", "network", "DC1, London", 0.58, 0.09, 0.47);
        Add("dc2-core-01", "198.51.100.10", "arista_eos", "DCS-7050SX3-48YC8", "4.32.2F", "network", "DC2, Manchester", 0.41, 0.15, 0.33);
        Add("dc2-core-02", "198.51.100.11", "arista_eos", "DCS-7050SX3-48YC8", "4.32.2F", "network", "DC2, Manchester", 0.39, 0.13, 0.34);
        Add("dc2-fw-01", "198.51.100.1", "fortigate", "FortiGate 200F", "7.4.4", "firewall", "DC2, Manchester", 0.28, 0.24, 0.49);
        Add("wlc-01", "192.0.2.30", "arubaos", "Aruba 7210", "8.11.2.1", "wireless", "DC1, London", 0.22, 0.19, 0.44);
        Add("ap-lobby-3", "203.0.113.131", "arubaos", "AP-515", "8.11.2.1", "wireless", "Office, Leeds", 0.18, 0.11, 0.29);
        Add("ap-floor2-1", "203.0.113.132", "arubaos", "AP-515", "8.11.2.1", "wireless", "Office, Leeds", 0.26, 0.09, 0.27);
        Add("leeds-sw-01", "203.0.113.10", "arubaos-cx", "6300M 48G", "10.13.1000", "network", "Office, Leeds", 0.31, 0.08, 0.31);
        Add("bristol-rtr-01", "203.0.113.65", "routeros", "CCR2004-1G-12S+2XS", "7.15.3", "network", "Branch, Bristol", 0, 0, 0, up: false);
        Add("bristol-sw-01", "203.0.113.66", "routeros", "CRS326-24G-2S+", "7.15.3", "network", "Branch, Bristol", 0, 0, 0, up: false);
        Add("dc-ups-1", "192.0.2.40", "apc", "Smart-UPS SRT 6000", "UPS 16.3", "power", "DC1, London", 0.1, 0, 0);
        Add("dc-pdu-2", "192.0.2.41", "apc", "AP8853 Rack PDU", "6.9.6", "power", "DC1, London", 0.1, 0, 0);
        Add("esx-01", "192.0.2.50", "vmware", "PowerEdge R760", "ESXi 8.0.3", "server", "DC1, London", 0.44, 0.38, 0.71);
        Add("esx-02", "192.0.2.51", "vmware", "PowerEdge R760", "ESXi 8.0.3", "server", "DC1, London", 0.49, 0.42, 0.76);
        Add("nas-01", "192.0.2.60", "dsm", "RS3621xs+", "DSM 7.2.2", "storage", "DC1, London", 0.36, 0.17, 0.33);
        Add("mon-01", "192.0.2.70", "linux", "Ubuntu 24.04 LTS", "6.8.0-45", "server", "DC1, London", 0.12, 0.21, 0.58);
        Add("printer-2f", "203.0.113.20", "hpprinter", "LaserJet M610", "2510", "printer", "Office, Leeds", 0, 0, 0, disabled: true);
        Add("cam-gate-1", "203.0.113.30", "axiscam", "AXIS P3268-LVE", "11.11.73", "appliance", "Office, Leeds", 0, 0, 0, up: false);
        Add("dc2-ups-1", "198.51.100.40", "eaton-ups", "9PX 6000i", "3.1.8", "power", "DC2, Manchester", 0.1, 0, 0);

        foreach (var device in _devices)
        {
            AddPortsFor(device);
        }
    }

    private void AddPortsFor(ExampleDevice d)
    {
        var names = d.Os switch
        {
            "iosxe" when d.Hardware.StartsWith("C9500", StringComparison.Ordinal) => new[] { "Te1/0/1", "Te1/0/2", "Te1/0/3", "Te1/0/4", "Te1/1/1", "Te1/1/2", "Gi0/0" },
            "iosxe" => new[] { "Gi1/0/1", "Gi1/0/2", "Gi1/0/3", "Gi1/0/12", "Gi1/0/19", "Gi1/0/24", "Gi1/0/40", "Gi1/0/41", "Gi1/0/48", "Te1/1/1", "Te1/1/2" },
            "junos" => new[] { "xe-0/0/0", "xe-0/0/1", "xe-0/0/2", "xe-0/0/3", "et-0/0/0", "fxp0" },
            "pfsense" => new[] { "ix0", "ix1", "ix2", "igc0" },
            "arista_eos" => new[] { "Ethernet1", "Ethernet2", "Ethernet10", "Ethernet49", "Ethernet50", "Management1" },
            "fortigate" => new[] { "port1", "port2", "wan1", "mgmt" },
            "arubaos" when d.Type == "wireless" && d.Name.StartsWith("ap", StringComparison.Ordinal) => new[] { "bond0", "radio0", "radio1" },
            "arubaos" => new[] { "GE0/0/0", "GE0/0/1" },
            "arubaos-cx" => new[] { "1/1/1", "1/1/2", "1/1/3", "1/1/4", "1/1/49", "1/1/50" },
            "routeros" => new[] { "sfp-sfpplus1", "sfp-sfpplus2", "ether1", "ether2" },
            "vmware" => new[] { "vmnic0", "vmnic1", "vmk0" },
            "dsm" or "linux" => new[] { "eth0", "eth1" },
            _ => new[] { "eth0" },
        };

        var random = new Random(Seed(d.Name));
        var index = 0;
        foreach (var name in names)
        {
            index++;
            var ten = name.StartsWith("Te", StringComparison.Ordinal) || name.StartsWith("xe", StringComparison.Ordinal) || name.StartsWith("ix", StringComparison.Ordinal)
                      || name.StartsWith("sfp", StringComparison.Ordinal) || name.StartsWith("Ethernet", StringComparison.Ordinal) || name.StartsWith("1/1/49", StringComparison.Ordinal);
            var speed = name.StartsWith("et-", StringComparison.Ordinal) ? 100_000_000_000L : ten ? 10_000_000_000L : 1_000_000_000L;
            var up = d.Up && !d.Disabled && !name.StartsWith("radio1", StringComparison.Ordinal) && !(name == "Gi1/0/48");
            var load = up ? Math.Clamp(d.Load * (0.4 + random.NextDouble() * 0.9), 0.01, 0.92) : 0;
            _ports.Add(new ExamplePort(_ports.Count + 1, d.Id, index, name, Alias(d, name), speed, up, load, random.Next(0, 4) == 0 && up && d.Name == "edge-fw-01" ? 37 : 0));
        }
    }

    private static string Alias(ExampleDevice d, string port) => (d.Name, port) switch
    {
        ("core-sw-01", "Te1/1/1") or ("core-sw-02", "Te1/1/1") => "edge-fw-01 uplink",
        ("core-sw-01", "Te1/1/2") or ("core-sw-02", "Te1/1/2") => "core interconnect",
        (_, "Te1/1/1") or (_, "Te1/1/2") => "core uplink",
        ("edge-rtr-01", "xe-0/0/0") => "Transit: upstream-pe.example.org",
        ("edge-rtr-01", "xe-0/0/1") => "WAN: DC2, Manchester",
        ("edge-rtr-01", "xe-0/0/2") => "WAN: Office, Leeds",
        ("edge-rtr-01", "xe-0/0/3") => "WAN: Branch, Bristol",
        ("edge-fw-01", "ix0") => "outside",
        ("edge-fw-01", _) => "inside",
        (_, "Gi1/0/24") => "wlc-01",
        ("dist-sw-01", "Gi1/0/19") => "Lobby display",
        ("dist-sw-02", "Gi1/0/12") => "Desk 2F-14",
        (_, "Gi1/0/40") or (_, "Gi1/0/41") => "power management",
        _ => string.Empty,
    };

    private void AddLinks()
    {
        void Link(string a, string aPort, string b, string bPort, string protocol = "lldp")
        {
            Side(a, aPort, b, bPort, protocol);
            Side(b, bPort, a, aPort, protocol);
        }

        void Side(string local, string localPort, string remote, string remotePort, string protocol)
        {
            var l = Device(local);
            var r = Device(remote);
            var lp = PortOf(l, localPort);
            var rp = PortOf(r, remotePort);
            if (lp is null || rp is null || !l.Up)
            {
                return;
            }

            _links.Add(new
            {
                id = _links.Count + 1,
                local_device_id = l.Id,
                local_port_id = lp.Id,
                remote_port_id = rp.Id,
                remote_port = remotePort,
                remote_hostname = r.Name + ".example.net",
                remote_device_id = r.Id,
                remote_platform = r.Hardware,
                protocol,
                remote_version = $"{r.Hardware}, {r.Version}",
                active = true,
            });
        }

        Link("edge-rtr-01", "xe-0/0/1", "dc2-core-01", "Ethernet49");
        Link("edge-rtr-01", "xe-0/0/2", "leeds-sw-01", "1/1/49");
        Link("edge-rtr-01", "xe-0/0/3", "bristol-rtr-01", "sfp-sfpplus1");
        Link("edge-rtr-01", "et-0/0/0", "edge-fw-01", "ix0");
        Link("edge-fw-01", "ix1", "core-sw-01", "Te1/1/1");
        Link("edge-fw-01", "ix2", "core-sw-02", "Te1/1/1");
        Link("core-sw-01", "Te1/1/2", "core-sw-02", "Te1/1/2");
        Link("core-sw-01", "Te1/0/1", "dist-sw-01", "Te1/1/1", "cdp");
        Link("core-sw-02", "Te1/0/1", "dist-sw-01", "Te1/1/2", "cdp");
        Link("core-sw-01", "Te1/0/2", "dist-sw-02", "Te1/1/1", "cdp");
        Link("core-sw-02", "Te1/0/2", "dist-sw-02", "Te1/1/2", "cdp");
        Link("dist-sw-01", "Gi1/0/1", "esx-01", "vmnic0");
        Link("dist-sw-01", "Gi1/0/2", "esx-02", "vmnic0");
        Link("dist-sw-01", "Gi1/0/3", "mon-01", "eth0");
        Link("dist-sw-01", "Gi1/0/40", "dc-ups-1", "eth0");
        Link("dist-sw-02", "Gi1/0/1", "nas-01", "eth0");
        Link("dist-sw-02", "Gi1/0/2", "esx-01", "vmnic1");
        Link("dist-sw-02", "Gi1/0/3", "esx-02", "vmnic1");
        Link("dist-sw-02", "Gi1/0/24", "wlc-01", "GE0/0/0");
        Link("dist-sw-02", "Gi1/0/41", "dc-pdu-2", "eth0");
        Link("dc2-core-01", "Ethernet50", "dc2-core-02", "Ethernet50");
        Link("dc2-core-01", "Ethernet1", "dc2-fw-01", "port1");
        Link("dc2-core-02", "Ethernet1", "dc2-fw-01", "port2");
        Link("dc2-core-02", "Ethernet10", "dc2-ups-1", "eth0");
        Link("leeds-sw-01", "1/1/1", "ap-lobby-3", "bond0");
        Link("leeds-sw-01", "1/1/2", "ap-floor2-1", "bond0");
        Link("leeds-sw-01", "1/1/3", "printer-2f", "eth0");
        Link("leeds-sw-01", "1/1/4", "cam-gate-1", "eth0");

        // A neighbour LibreNMS doesn't monitor: the transit provider's router.
        var edge = Device("edge-rtr-01");
        _links.Add(new
        {
            id = _links.Count + 1,
            local_device_id = edge.Id,
            local_port_id = PortOf(edge, "xe-0/0/0")!.Id,
            remote_port_id = (int?)null,
            remote_port = "xe-4/1/7",
            remote_hostname = "upstream-pe.example.org",
            remote_device_id = 0,
            remote_platform = "Juniper MX960",
            protocol = "lldp",
            remote_version = "22.4R3",
            active = true,
        });
    }

    private void AddSensors()
    {
        void Sensor(string device, string cls, string descr, double current, double? high, double? highWarn, double? low = null, double? lowWarn = null, bool pin = false, int? module = null)
        {
            var d = Device(device);
            var id = 1000 + _sensors.Count;
            _sensors.Add(new
            {
                sensor_id = id,
                device_id = d.Id,
                sensor_class = cls,
                sensor_descr = descr,
                sensor_index = (_sensors.Count + 1).ToString(CultureInfo.InvariantCulture),
                sensor_current = current,
                sensor_limit = high,
                sensor_limit_warn = highWarn,
                sensor_limit_low = low,
                sensor_limit_low_warn = lowWarn,
                lastupdate = Stamp(_now.AddMinutes(-1)),
                group = module is null ? null : "transceiver",
                entPhysicalIndex = module,
                entPhysicalIndex_measured = module is null ? null : "ports",
            });

            if (pin)
            {
                PinnedSensors.Add((id, d.Id, cls, device, descr));
            }
        }

        foreach (var d in _devices.Where(d => d.Type is "network" or "firewall" && d.Up))
        {
            Sensor(d.Name, "temperature", "Inlet", d.Name == "core-sw-02" ? 71 : 31 + d.Id % 9, 70, 60, 5, 10, pin: d.Name == "core-sw-01");
            Sensor(d.Name, "temperature", "Outlet", d.Name == "core-sw-02" ? 78 : 42 + d.Id % 7, 85, 75);
            Sensor(d.Name, "fanspeed", "Fan 1", 3200 + d.Id * 40, 9000, 8000, 1000, 1500, pin: d.Name == "edge-fw-01");
            Sensor(d.Name, "fanspeed", "Fan 2", 3150 + d.Id * 35, 9000, 8000, 1000, 1500);
            Sensor(d.Name, "power", "PSU 1 output", 182 + d.Id * 3, 650, 600);
            Sensor(d.Name, "voltage", "PSU 1 input", 231.4, 264, 254, 196, 207);
        }

        // The featured switch has more to show in its temperature graph.
        Sensor("core-sw-01", "temperature", "Supervisor", 58, 85, 75);
        Sensor("core-sw-01", "temperature", "ASIC", 66, 80, 70);
        Sensor("core-sw-01", "temperature", "PSU 1", 39, 70, 60);
        Sensor("core-sw-01", "temperature", "PSU 2", 41, 70, 60);

        // Optics (#158): each module's readings share its ENTITY-MIB index, as
        // LibreNMS files them. The edge router's QSFP28 has four lanes, one of
        // them running low.
        foreach (var (name, port) in new[] { ("core-sw-01", "Te1/1/1"), ("core-sw-02", "Te1/1/1"), ("edge-rtr-01", "xe-0/0/0") })
        {
            var module = TransceiverIndex(name, port);
            Sensor(name, "dbm", port + " Rx power", -3.1 - Device(name).Id * 0.2, 1, 0, -14, -12.5, module: module);
            Sensor(name, "dbm", port + " Tx power", -2.4, 1, 0, -10, -8, module: module);
            Sensor(name, "current", port + " Tx bias", 0.0071 + Device(name).Id * 0.0001, 0.0131, 0.0125, 0.002, 0.0025, module: module);
            Sensor(name, "temperature", port + " Module temperature", 34 + Device(name).Id % 5, 78, 73, -8, -3, module: module);
            Sensor(name, "voltage", port + " Supply voltage", 3.29, 3.63, 3.47, 2.97, 3.13, module: module);
        }

        var qsfp = TransceiverIndex("edge-rtr-01", "et-0/0/0");
        foreach (var (lane, rx) in new[] { (1, -1.9), (2, -2.3), (3, -11.4), (4, -2.0) })
        {
            Sensor("edge-rtr-01", "dbm", $"et-0/0/0 Lane {lane} Rx power", rx, 4.5, 3.5, -14.4, -10.4, module: qsfp);
            Sensor("edge-rtr-01", "dbm", $"et-0/0/0 Lane {lane} Tx power", 0.4 + lane * 0.1, 4.5, 3.5, -6.5, -4.3, module: qsfp);
        }

        Sensor("edge-rtr-01", "temperature", "et-0/0/0 Module temperature", 41, 75, 70, -5, 0, module: qsfp);

        Sensor("ap-lobby-3", "signal", "Client signal (average)", -79, null, null, -85, -75, pin: true);
        Sensor("ap-floor2-1", "signal", "Client signal (average)", -61, null, null, -85, -75);
        Sensor("dc-ups-1", "load", "Output load", 61, 95, 85, pin: true);
        Sensor("dc-ups-1", "runtime", "Battery runtime", 34, null, null, 5, 10);
        Sensor("dc-ups-1", "charge", "Battery charge", 100, null, null, 20, 40);
        Sensor("dc-ups-1", "temperature", "Battery", 24, 40, 35);
        Sensor("dc-pdu-2", "current", "Bank 1", 13.4, 16, 12.8);
        Sensor("dc-pdu-2", "current", "Bank 2", 9.1, 16, 12.8);
        Sensor("dc2-ups-1", "load", "Output load", 44, 95, 85);
        Sensor("esx-01", "temperature", "System board inlet", 23, 47, 42);
        Sensor("esx-02", "temperature", "System board inlet", 24, 47, 42);
        Sensor("nas-01", "temperature", "System", 38, 70, 60);
        Sensor("mon-01", "humidity", "Rack 3 humidity", 41, 80, 70, 15, 20);
    }

    private void AddRules()
    {
        void Rule(string name, string severity, string field, string op, string value, bool disabled = false)
        {
            var builder = JsonSerializer.Serialize(new
            {
                condition = "AND",
                rules = new[] { new { id = field, field, type = "string", input = "text", @operator = op, value } },
                valid = true,
            });

            _rules.Add(new
            {
                id = _rules.Count + 1,
                name,
                severity,
                rule = string.Empty,
                builder,
                query = string.Empty,
                extra = new { mute = false, count = -1, delay = 300, invert = false, interval = 300, recovery = true, acknowledgement = true },
                notes = string.Empty,
                proc = (string?)null,
                disabled,
                invert_map = false,
                devices = Array.Empty<int>(),
                groups = Array.Empty<int>(),
                locations = Array.Empty<int>(),
            });
        }

        Rule("Device Down! Due to no ICMP response.", "critical", "macros.device_down", "equal", "1");
        Rule("Sensor over limit", "critical", "macros.sensor_over_limit", "equal", "1");
        Rule("Port errors rising", "warning", "ports.ifInErrors_rate", "greater", "10");
        Rule("Port utilisation over 80%", "warning", "macros.port_usage_perc", "greater_or_equal", "80");
        Rule("Wireless signal below threshold", "warning", "wireless_sensors.sensor_current", "less", "-75");
        Rule("PDU bank load over 80%", "warning", "sensors.sensor_current", "greater", "12.8");
        Rule("Storage over 85%", "warning", "storage.storage_perc", "greater", "85");
        Rule("Device rebooted", "warning", "devices.uptime", "less", "300");
        Rule("BGP session down", "critical", "bgpPeers.bgpPeerState", "not_equal", "established");
        Rule("UPS on battery", "critical", "sensors.sensor_current", "equal", "2", disabled: true);
    }

    private void AddAlerts()
    {
        void Alert(string device, int ruleId, int state, int minutesAgo, string? note = null)
        {
            var d = Device(device);
            var rule = _rules[ruleId - 1];
            _alerts.Add(new
            {
                id = 500 + _alerts.Count,
                device_id = d.Id,
                rule_id = ruleId,
                state,
                alerted = 1,
                open = 1,
                note = note ?? string.Empty,
                timestamp = Stamp(_now.AddMinutes(-minutesAgo)),
                info = string.Empty,
                hostname = d.Name,
                severity = (string)rule.GetType().GetProperty("severity")!.GetValue(rule)!,
                name = (string)rule.GetType().GetProperty("name")!.GetValue(rule)!,
                proc = (string?)null,
                notes = string.Empty,
            });
        }

        Alert("core-sw-02", 2, 1, 2);
        Alert("bristol-rtr-01", 1, 1, 18);
        Alert("bristol-sw-01", 1, 1, 18);
        Alert("cam-gate-1", 1, 2, 74, "Contractor has the gate camera on the bench until Tuesday");
        Alert("edge-fw-01", 3, 1, 6);
        Alert("ap-lobby-3", 5, 1, 14);
        Alert("dc-pdu-2", 6, 1, 32);
        Alert("dist-sw-02", 4, 1, 47);
        Alert("esx-02", 7, 2, 128, "Old snapshots being cleared tonight");
        Alert("dc2-core-02", 8, 1, 9);
    }

    private void AddEvents()
    {
        void Event(string device, int minutesAgo, string type, string message, int severity)
        {
            var d = Device(device);
            _events.Add(new
            {
                event_id = 9000 + _events.Count,
                device_id = d.Id,
                datetime = Stamp(_now.AddMinutes(-minutesAgo)),
                message,
                type,
                username = (string?)null,
                severity,
                hostname = d.Name,
                sysName = d.Name,
            });
        }

        Event("core-sw-02", 2, "sensor", "Inlet temperature over limit: 71 °C (limit 70 °C)", 5);
        Event("edge-fw-01", 6, "interface", "ix1: input errors rising (37/s)", 4);
        Event("dc2-core-02", 9, "reboot", "Device rebooted after 214 days up", 4);
        Event("ap-lobby-3", 14, "wireless", "Average client signal -79 dBm", 4);
        Event("bristol-rtr-01", 18, "system", "Device status changed to Down from icmp check.", 5);
        Event("bristol-sw-01", 18, "system", "Device status changed to Down from icmp check.", 5);
        Event("core-sw-01", 23, "interface", "Te1/0/3: ifOperStatus changed to up", 1);
        Event("dc-pdu-2", 32, "sensor", "Bank 1 current 13.4 A (warning 12.8 A)", 4);
        Event("dist-sw-02", 47, "interface", "Gi1/0/24: utilisation over 80% inbound", 4);
        Event("edge-rtr-01", 63, "bgp", "BGP session with 203.0.113.254 established", 1);
        Event("cam-gate-1", 74, "system", "Device status changed to Down from icmp check.", 5);
        Event("esx-02", 128, "storage", "datastore1 at 87% used", 4);
        Event("leeds-sw-01", 190, "discovery", "Discovered 2 new neighbours over LLDP", 2);
        Event("nas-01", 260, "system", "Firmware updated to DSM 7.2.2", 2);
        Event("core-sw-01", 410, "config", "Configuration saved by netops", 2);
    }

    // ------------------------------------------------------------ JSON shapes

    private object DeviceJson(ExampleDevice d)
    {
        var location = _locations[d.Location];
        var parents = _parents.GetValueOrDefault(d.Id) ?? [];
        return new
        {
            device_id = d.Id,
            hostname = d.Name + ".example.net",
            sysName = d.Name,
            display = d.Name,
            ip = d.Ip,
            os = d.Os,
            hardware = d.Hardware,
            version = d.Version,
            location = d.Location,
            location_id = location.Id,
            lat = location.Lat,
            lng = location.Lng,
            type = d.Type,
            purpose = string.Empty,
            notes = string.Empty,
            sysDescr = $"{d.Hardware}, {d.Version}",
            sysContact = "netops@example.net",
            sysObjectID = ".1.3.6.1.4.1.9.1.2494",
            serial = d.Serial,
            inserted = Stamp(_now.AddDays(-400 + d.Id % 365)),
            last_discovered = LastDiscovered(d.Id),
            last_polled = Stamp(LastPolled(d)),
            last_polled_timetaken = PollSeconds(d),
            status = d.Up ? 1 : 0,
            disabled = d.Disabled ? 1 : 0,
            ignore = 0,
            uptime = d.Up ? 18_489_600L + d.Id % 365 * 86_400L : 0L,
            poller_group = PollerGroupOf(d),
            dependency_parent_id = JoinParents(parents, p => p.Id.ToString(CultureInfo.InvariantCulture)),
            dependency_parent_hostname = JoinParents(parents, p => p.Name + ".example.net"),
        };
    }

    private object PortJson(ExamplePort p) => new
    {
        port_id = p.Id,
        device_id = p.DeviceId,
        ifIndex = p.Index,
        ifName = p.Name,
        ifDescr = p.Name,
        ifAlias = AliasNow(p),
        ifType = "ethernetCsmacd",
        ifSpeed = p.Speed,
        ifDuplex = "fullDuplex",
        ifMtu = 9216,
        ifVrf = VrfOf(p),
        ifPhysAddress = "02:00:5e:" + (p.Id / 256 % 256).ToString("x2", CultureInfo.InvariantCulture) + ":" + (p.Id % 256).ToString("x2", CultureInfo.InvariantCulture) + ":" + ((p.Id >> 16) + 1).ToString("x2", CultureInfo.InvariantCulture),
        ifOperStatus = p.Up ? "up" : "down",
        ifAdminStatus = "up",
        ifInOctets_rate = p.Speed / 8.0 * p.Load,
        ifOutOctets_rate = p.Speed / 8.0 * p.Load * 0.42,
        ifInErrors_rate = (double)p.Errors,
        ifOutErrors_rate = 0.0,
        ifInErrors_delta = p.Errors * 300L,
        ifOutErrors_delta = 0L,
        ifInUcastPkts_rate = p.Speed / 8.0 * p.Load / 900,
        ifOutUcastPkts_rate = p.Speed / 8.0 * p.Load / 1400,
        ignore = 0,
        disabled = 0,
        deleted = 0,
    };

    // ------------------------------------------------------------ helpers

    private ExampleDevice Device(string name) => _devices.First(d => d.Name == name);

    private ExamplePort? PortOf(ExampleDevice device, string name) => _ports.FirstOrDefault(p => p.DeviceId == device.Id && p.Name == name);

    /// <summary>A module's ENTITY-MIB index: its port's ifIndex, as several vendors number them.</summary>
    private int TransceiverIndex(string device, string port) => PortOf(Device(device), port)!.Index;

    /// <summary>
    /// The example optics (#158): the modules <see cref="AddSensors"/> gives
    /// readings to, plus one LibreNMS couldn't place in a port and a copper
    /// SFP without diagnostics.
    /// </summary>
    private IEnumerable<object> Transceivers(ExampleDevice device)
    {
        object Module(int id, string port, string type, string vendor, string model, int? distance, int? wavelength, string connector, int channels, bool? ddm, bool linked = true)
        {
            var p = PortOf(device, port)!;
            return new
            {
                id,
                device_id = device.Id,
                port_id = linked ? p.Id : (int?)null,
                index = p.Index.ToString(CultureInfo.InvariantCulture),
                entity_physical_index = p.Index,
                type,
                vendor,
                oui = (string?)null,
                model,
                revision = "A",
                serial = $"EXAMPLE{device.Id:D2}{p.Index:D3}",
                date = "2025-03-14",
                ddm,
                encoding = (string?)null,
                cable = connector == "RJ45" ? "Copper" : wavelength > 1000 ? "SM" : "MM",
                distance,
                wavelength,
                connector,
                channels,
            };
        }

        return device.Name switch
        {
            "core-sw-01" => new[]
            {
                Module(1, "Te1/1/1", "SFP-10GBase-LR", "Cisco", "SFP-10G-LR", 10000, 1310, "LC", 1, true),
                Module(2, "Te1/0/4", "SFP-10GBase-T", "Example Optics", "EX-SFP-10G-T", 30, null, "RJ45", 1, null),
            },
            "core-sw-02" => new[]
            {
                Module(3, "Te1/1/1", "SFP-10GBase-LR", "Cisco", "SFP-10G-LR", 10000, 1310, "LC", 1, true),
                Module(4, "Te1/1/2", "SFP-10GBase-SR", "Example Optics", "EX-SFP-10G-SR", 300, 850, "LC", 1, null, linked: false),
            },
            "edge-rtr-01" => new[]
            {
                Module(5, "xe-0/0/0", "SFP+-10G-LR", "Juniper", "SFPP-10GE-LR", 10000, 1310, "LC", 1, true),
                Module(6, "et-0/0/0", "QSFP28-100G-LR4", "Juniper", "QSFP-100GBASE-LR4", 10000, 1310, "LC", 4, true),
            },
            _ => Array.Empty<object>(),
        };
    }

    private static int Prop(object o, string name) => Convert.ToInt32(o.GetType().GetProperty(name)!.GetValue(o), CultureInfo.InvariantCulture);

    /// <summary>A device's traffic now, in and out, in Gb/s - its ports' rates added up, as the legend does.</summary>
    private (double In, double Out) TrafficNow(ExampleDevice device)
    {
        var ports = _ports.Where(p => p.DeviceId == device.Id).ToList();
        return (ports.Sum(p => p.Speed * p.Load) / 1e9, ports.Sum(p => p.Speed * p.Load * 0.42) / 1e9);
    }

    /// <summary>A device's sensors (of one class), by description - LibreNMS's order in its sensor graphs.</summary>
    private List<object> SensorsOf(ExampleDevice device, string? sensorClass = null)
        => _sensors
            .Where(s => Prop(s, "device_id") == device.Id)
            .Where(s => sensorClass is null || string.Equals((string)s.GetType().GetProperty("sensor_class")!.GetValue(s)!, sensorClass, StringComparison.OrdinalIgnoreCase))
            .OrderBy(Descr, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string Descr(object sensor) => (string)sensor.GetType().GetProperty("sensor_descr")!.GetValue(sensor)!;

    private static double Current(object sensor) => Convert.ToDouble(sensor.GetType().GetProperty("sensor_current")!.GetValue(sensor), CultureInfo.InvariantCulture);

    private static int IdOf(object o) => Prop(o, "id");

    private static int StateOf(object o) => Prop(o, "state");

    private static int DeviceIdOf(object o) => Prop(o, "device_id");

    private static int LocalDeviceOf(object o) => Prop(o, "local_device_id");

    private static string? HostOf(object o) => o.GetType().GetProperty("hostname")!.GetValue(o) as string;

    /// <summary>As LibreNMS keeps it: cleared when discovery is asked for, and set once it has run.</summary>
    private string? LastDiscovered(int deviceId)
    {
        if (!_discoveries.TryGetValue(deviceId, out var requested)) return Stamp(_now.AddHours(-3).AddMinutes(-deviceId));
        var finished = requested + DiscoveryTime;
        return _time.GetUtcNow().UtcDateTime < finished ? null : Stamp(finished);
    }

    private static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static int Seed(string text)
    {
        var hash = 17;
        foreach (var c in text)
        {
            hash = unchecked(hash * 31 + c);
        }

        return hash;
    }

    private static (string Path, IReadOnlyDictionary<string, string> Query) Split(string target)
    {
        var q = target.IndexOf('?', StringComparison.Ordinal);
        var path = q < 0 ? target : target[..q];
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (q >= 0)
        {
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                query[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
            }
        }

        return (path, query);
    }

    private static DemoResponse Collection(string property, IEnumerable<object> items)
    {
        var list = items.ToList();
        return Ok(new Dictionary<string, object?> { [property] = list, ["count"] = list.Count });
    }

    private static DemoResponse Ok(Dictionary<string, object?> fields, bool unhandled = false)
    {
        var envelope = new Dictionary<string, object?> { ["status"] = "ok" };
        foreach (var (key, value) in fields)
        {
            envelope[key] = value;
        }

        return new DemoResponse(JsonSerializer.Serialize(envelope, Json), Unhandled: unhandled);
    }

    private static DemoResponse Fail(int status, string message)
        => new(JsonSerializer.Serialize(new { status = "error", message }, Json), Status: status);

    /// <summary>
    /// A graph as the request asks for it: the SVG desktop draws, or, for
    /// <c>graph_type=png&amp;output=base64</c>, a PNG in LibreNMS's JSON envelope - the
    /// form the Intelligence graph lookup asks for, so it can hand the image to a model.
    /// </summary>
    /// <remarks>
    /// Two knowing differences from LibreNMS: <c>graph_type=png</c> without base64 still
    /// gets SVG (LibreNMS sends raw PNG, which <see cref="DemoResponse"/>'s text body can't
    /// carry, and nothing asks for it), and <c>graph_type=svg&amp;output=base64</c> gets plain
    /// SVG. MCP's small-image check asks for that, but only after a PNG under 2 KB, and the
    /// demo's PNGs are larger.
    /// </remarks>
    private static DemoResponse Graph(DemoChart chart, IReadOnlyDictionary<string, string> query, bool legend = true)
    {
        if (query.TryGetValue("graph_type", out var type) && type == "png" && query.TryGetValue("output", out var output) && output == "base64")
        {
            var image = new Dictionary<string, string> { ["image"] = Convert.ToBase64String(chart.ToPng(legend)), ["content-type"] = "image/png" };
            return Ok(new Dictionary<string, object?> { ["image"] = image });
        }

        var svg = chart.ToSvg();
        return new(legend ? svg : DemoGraphs.WithoutLegend(svg), "image/svg+xml");
    }

    private sealed record ExampleDevice(int Id, string Name, string Ip, string Os, string Hardware, string Version, string Type, string Location, double Load, double Cpu, double Memory, bool Up, bool Disabled, string Serial);

    private sealed record ExamplePort(int Id, int DeviceId, int Index, string Name, string Alias, long Speed, bool Up, double Load, int Errors);
}
