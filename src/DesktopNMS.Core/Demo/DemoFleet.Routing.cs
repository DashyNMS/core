using System.Globalization;
using System.Net;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// How the example network routes (#221): BGP between the sites and to a
/// transit provider, OSPF inside DC1 and a few VRFs. The branch being down has
/// taken its session with it, the IPv6 transit session has just come back, and
/// one OSPF neighbour is stuck part way.
/// </summary>
internal sealed partial class DemoFleet
{
    private readonly List<ExampleBgp> _bgp = [];
    private readonly List<ExampleOspf> _ospf = [];
    private readonly List<ExampleVrf> _vrfs = [];

    private void AddRouting()
    {
        AddVrfs();
        AddBgp();
        AddOspf();
    }

    private void AddVrfs()
    {
        void Add(string device, string name, string? distinguisher, string description, long? localAs, params string[] ports)
        {
            var d = Device(device);
            _vrfs.Add(new ExampleVrf(_vrfs.Count + 1, d.Id, name, distinguisher, description, localAs, ports.Select(p => PortOf(d, p)!.Id).ToHashSet()));
        }

        Add("core-sw-01", "Mgmt-vrf", null, "Management", null, "Gi0/0");
        Add("core-sw-02", "Mgmt-vrf", null, "Management", null, "Gi0/0");
        Add("edge-rtr-01", "GUEST", "65001:20", "Guest internet breakout", 65001, "xe-0/0/2");
        Add("dc2-core-01", "GUEST", "65002:20", "Guest internet breakout", 65002, "Ethernet1", "Ethernet2");
        Add("dc2-core-01", "MGMT", "65002:99", "Management", null, "Management1");
        Add("dc2-core-02", "MGMT", "65002:99", "Management", null, "Management1");
    }

    private void AddBgp()
    {
        void Add(string device, long localAs, string local, string peer, long remoteAs, string remoteName, string description,
            string state, TimeSpan up, bool shutDown = false, string? error = null, string? vrf = null, int updates = 0)
        {
            var d = Device(device);
            _bgp.Add(new ExampleBgp(_bgp.Count + 1, d.Id, localAs, local, peer, remoteAs, remoteName, description, state, shutDown, (long)up.TotalSeconds, error,
                vrf is null ? null : _vrfs.First(v => v.DeviceId == d.Id && v.Name == vrf).Id, updates));
        }

        var settled = new TimeSpan(41, 6, 12, 0);

        // The same session its event log entry says came up.
        Add("edge-rtr-01", 65001, "203.0.113.253", "203.0.113.254", 64500, "EXAMPLE-TRANSIT", "Transit", "established", TimeSpan.FromMinutes(63), updates: 184_220);
        Add("edge-rtr-01", 65001, "2001:db8:ffff::2", "2001:db8:ffff::1", 64500, "EXAMPLE-TRANSIT", "Transit IPv6", "established", TimeSpan.FromMinutes(12), error: "Hold Timer Expired", updates: 61_480);
        Add("edge-rtr-01", 65001, "192.0.2.2", "198.51.100.10", 65002, string.Empty, "DC2, Manchester", "established", settled, updates: 2_310);
        Add("edge-rtr-01", 65001, "192.0.2.2", "203.0.113.65", 65004, string.Empty, "Branch, Bristol", "active", TimeSpan.Zero, error: "Hold Timer Expired", updates: 412);
        Add("edge-rtr-01", 65001, "203.0.113.249", "203.0.113.250", 64511, "EXAMPLE-PEER", "Old peering", "idle", TimeSpan.Zero, shutDown: true);
        Add("dc2-core-01", 65002, "198.51.100.10", "192.0.2.2", 65001, string.Empty, "DC1, London", "established", settled, updates: 2_284);
        Add("dc2-core-01", 65002, "198.51.100.10", "198.51.100.11", 65002, string.Empty, "dc2-core-02", "established", settled, updates: 1_905);
        Add("dc2-core-02", 65002, "198.51.100.11", "198.51.100.10", 65002, string.Empty, "dc2-core-01", "established", settled, updates: 1_911);
        Add("dc2-core-01", 65002, "198.51.100.10", "198.51.100.1", 65010, string.Empty, "Guest firewall", "established", new TimeSpan(9, 2, 5, 0), vrf: "GUEST", updates: 96);

        // As it was when the branch was last polled.
        Add("bristol-rtr-01", 65004, "203.0.113.65", "192.0.2.2", 65001, string.Empty, "DC1, London", "established", settled, updates: 398);
    }

    private void AddOspf()
    {
        void Side(string device, string port, string neighbour, string state, long events)
        {
            var d = Device(device);
            _ospf.Add(new ExampleOspf(_ospf.Count + 1, d.Id, PortOf(d, port)!.Id, Device(neighbour).Ip, null, state, events));
        }

        void Pair(string a, string aPort, string b, string bPort, string state = "full", long events = 6)
        {
            Side(a, aPort, b, state, events);
            Side(b, bPort, a, state, events);
        }

        Pair("core-sw-01", "Te1/1/2", "core-sw-02", "Te1/1/2");
        Pair("core-sw-01", "Te1/1/1", "edge-fw-01", "ix1");
        Pair("core-sw-02", "Te1/1/1", "edge-fw-01", "ix2");
        Pair("core-sw-01", "Te1/0/1", "dist-sw-01", "Te1/1/1");
        Pair("core-sw-02", "Te1/0/1", "dist-sw-01", "Te1/1/2");
        Pair("core-sw-01", "Te1/0/2", "dist-sw-02", "Te1/1/1");

        // Each end sees it differently, as a pair with unlike MTUs does.
        Side("core-sw-02", "Te1/0/2", "dist-sw-02", "exchangeStart", 148);
        Side("dist-sw-02", "Te1/1/2", "core-sw-02", "exchange", 151);

        void SideV3(string device, string port, string neighbour, string address)
        {
            var d = Device(device);
            _ospf.Add(new ExampleOspf(_ospf.Count + 1, d.Id, PortOf(d, port)!.Id, Device(neighbour).Ip, address, "full", 6));
        }

        SideV3("core-sw-01", "Te1/1/2", "core-sw-02", "fe80:0000:0000:0000:0000:0000:0000:0011");
        SideV3("core-sw-02", "Te1/1/2", "core-sw-01", "fe80:0000:0000:0000:0000:0000:0000:0010");
    }

    /// <summary>The VRF a port is in, as LibreNMS's <c>ifVrf</c> has it: 0 for none.</summary>
    private int VrfOf(ExamplePort port) => _vrfs.FirstOrDefault(v => v.PortIds.Contains(port.Id))?.Id ?? 0;

    /// <summary>Null when the path isn't routing's.</summary>
    private DemoResponse? RoutingRoute(string[] parts, IReadOnlyDictionary<string, string> query)
    {
        var route = string.Join('/', parts);
        if (route is not ("bgp" or "ospf" or "ospfv3" or "routing/vrf"))
        {
            return null;
        }

        ExampleDevice? only = null;
        if (query.TryGetValue("hostname", out var host) && host.Length > 0)
        {
            only = _devices.FirstOrDefault(d => d.Id.ToString(CultureInfo.InvariantCulture) == host || d.Name == host || d.Name + ".example.net" == host);
            if (only is null)
            {
                return Fail(404, $"Device {host} not found");
            }
        }

        bool Wanted(int deviceId) => only is null || only.Id == deviceId;

        switch (route)
        {
            case "bgp":
                return Collection("bgp_sessions", _bgp.Where(s => Wanted(s.DeviceId) && Matches(s, query)).Select(BgpJson));

            case "ospf":
                return Collection("ospf_neighbours", _ospf.Where(n => n.V3Address is null && Wanted(n.DeviceId)).Select(OspfJson));

            // LibreNMS says "none" with an error for these two.
            case "ospfv3":
                var v3 = _ospf.Where(n => n.V3Address is not null && Wanted(n.DeviceId)).Select(Ospfv3Json).ToList();
                return v3.Count == 0 ? Fail(500, "Error retrieving ospfv3_nbrs") : Collection("ospfv3_neighbours", v3);

            default:
                var vrfs = _vrfs.Where(v => Wanted(v.DeviceId) && (!query.TryGetValue("vrfname", out var name) || name == v.Name)).Select(VrfJson).ToList();
                return vrfs.Count == 0 ? Fail(404, "VRFs do not exist") : Collection("vrfs", vrfs);
        }
    }

    private static bool Matches(ExampleBgp session, IReadOnlyDictionary<string, string> query)
    {
        bool Is(string name, Func<string, bool> matches) => !query.TryGetValue(name, out var wanted) || wanted.Length == 0 || matches(wanted);

        static bool SameAddress(string a, string b) => IPAddress.TryParse(a, out var x) && IPAddress.TryParse(b, out var y) && x.Equals(y);

        return Is("asn", w => session.LocalAs.ToString(CultureInfo.InvariantCulture) == w)
            && Is("remote_asn", w => session.RemoteAs.ToString(CultureInfo.InvariantCulture) == w)
            && Is("local_address", w => SameAddress(session.Local, w))
            && Is("remote_address", w => SameAddress(session.Peer, w))
            && Is("bgp_state", w => string.Equals(session.State, w, StringComparison.OrdinalIgnoreCase))
            && Is("bgp_family", w => session.Local.Contains(':') == (w == "6"));
    }

    /// <summary>LibreNMS stores IPv6 addresses written out in full.</summary>
    private static string Stored(string address)
    {
        var ip = IPAddress.Parse(address);
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return address;
        }

        var hex = Convert.ToHexStringLower(ip.GetAddressBytes());
        return string.Join(':', Enumerable.Range(0, 8).Select(i => hex.Substring(i * 4, 4)));
    }

    private static object BgpJson(ExampleBgp s) => new
    {
        bgpPeer_id = s.Id,
        device_id = s.DeviceId,
        vrf_id = s.VrfId,
        astext = s.RemoteName,
        bgpPeerIdentifier = Stored(s.Peer),
        bgpPeerRemoteAs = s.RemoteAs,
        bgpPeerState = s.State,
        bgpPeerAdminStatus = s.IsShutDown ? "stop" : "start",
        bgpPeerLastErrorCode = s.LastError is null ? (int?)null : 4,
        bgpPeerLastErrorSubCode = s.LastError is null ? (int?)null : 0,
        bgpPeerLastErrorText = s.LastError,
        bgpPeerIface = (int?)null,
        bgpLocalAddr = Stored(s.Local),
        bgpPeerRemoteAddr = Stored(s.Peer),
        bgpPeerDescr = s.Description,
        bgpPeerInUpdates = s.Updates,
        bgpPeerOutUpdates = s.Updates / 7,
        bgpPeerInTotalMessages = s.Updates * 2,
        bgpPeerOutTotalMessages = s.Updates,
        bgpPeerFsmEstablishedTime = s.EstablishedSeconds,
        bgpPeerInUpdateElapsedTime = 30,
        context_name = string.Empty,
    };

    private static object OspfJson(ExampleOspf n) => new
    {
        id = n.Id,
        device_id = n.DeviceId,
        port_id = n.PortId,
        ospf_nbr_id = n.RouterId + ".0",
        ospfNbrIpAddr = n.RouterId,
        ospfNbrAddressLessIndex = 0,
        ospfNbrRtrId = n.RouterId,
        ospfNbrOptions = 82,
        ospfNbrPriority = 1,
        ospfNbrState = n.State,
        ospfNbrEvents = n.Events,
        context_name = string.Empty,
    };

    private static object Ospfv3Json(ExampleOspf n) => new
    {
        id = n.Id,
        device_id = n.DeviceId,
        port_id = n.PortId,
        router_id = n.RouterId,
        ospfv3NbrAddressType = "ipv6z",
        ospfv3NbrAddress = n.V3Address,
        ospfv3NbrPriority = 1,
        ospfv3NbrState = n.State,
        ospfv3NbrEvents = n.Events,
        context_name = string.Empty,
    };

    private static object VrfJson(ExampleVrf v) => new
    {
        vrf_id = v.Id,
        vrf_oid = v.Id.ToString(CultureInfo.InvariantCulture),
        vrf_name = v.Name,
        bgpLocalAs = v.LocalAs,
        mplsVpnVrfRouteDistinguisher = v.Distinguisher,
        mplsVpnVrfDescription = v.Description,
        device_id = v.DeviceId,
    };

    private sealed record ExampleBgp(int Id, int DeviceId, long LocalAs, string Local, string Peer, long RemoteAs, string RemoteName, string Description,
        string State, bool IsShutDown, long EstablishedSeconds, string? LastError, int? VrfId, int Updates);

    /// <param name="V3Address">Set for an OSPFv3 neighbour, which LibreNMS keeps apart.</param>
    private sealed record ExampleOspf(int Id, int DeviceId, int PortId, string RouterId, string? V3Address, string State, long Events);

    private sealed record ExampleVrf(int Id, int DeviceId, string Name, string? Distinguisher, string Description, long? LocalAs, IReadOnlySet<int> PortIds);
}
