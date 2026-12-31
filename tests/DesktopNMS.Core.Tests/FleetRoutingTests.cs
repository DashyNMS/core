using System.Net;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Devices;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>BGP, OSPF and VRFs for the whole network (#221).</summary>
public class FleetRoutingTests
{
    private const string Fixtures = "26.12.2/routing/";

    [Fact]
    public async Task Every_devices_sessions_neighbours_and_VRFs_take_a_request_each()
    {
        var server = new LibreNmsFixtureServer()
            .Serve("bgp", Fixtures + "bgp.json")
            .Serve("ospfv3", Fixtures + "ospfv3.json")
            .Serve("ospf", Fixtures + "ospf.json")
            .Serve("routing/vrf", Fixtures + "vrf.json");
        var api = new LibreNmsResourceApis(server).Routing;

        var bgp = await api.ListAllBgpSessionsAsync();
        var ospf = await api.ListAllOspfNeighboursAsync();
        var ospfv3 = await api.ListAllOspfv3NeighboursAsync();
        var vrfs = await api.ListAllVrfsAsync();

        // No hostname, which is what makes it every device.
        Assert.Equal(new[] { "bgp", "ospf", "ospfv3", "routing/vrf" }, server.Requests);
        Assert.Equal(new[] { 11, 12 }, bgp.Select(s => s.DeviceId));
        Assert.Equal(("2001:db8::1", 1234567L, true), (bgp[0].PeerAddressText, bgp[0].EstablishedSeconds, bgp[0].IsEstablished));
        Assert.Equal((4200000001L, 7, "Hold Timer Expired"), (bgp[1].RemoteAs, bgp[1].VrfId, bgp[1].LastErrorText));
        Assert.Equal((101, "full"), (ospf[0].PortId, ospf[0].State));
        Assert.Equal((null, "GUEST"), (ospf[1].PortId, ospf[1].ContextName));
        Assert.Equal("192.0.2.250", Assert.Single(ospfv3).RouterId);
        Assert.Equal(new (string, int, long?)[] { ("GUEST", 12, 65001L), ("Mgmt-vrf", 11, null) }, vrfs.Select(v => (v.Name!, v.DeviceId, v.LocalAs)));
    }

    [Fact]
    public async Task Sessions_can_be_narrowed_by_the_server()
    {
        var server = new LibreNmsFixtureServer().Serve("bgp", Fixtures + "bgp.json");
        var api = new LibreNmsResourceApis(server).Routing;

        await api.ListAllBgpSessionsAsync(new BgpSessionFilter());
        await api.ListAllBgpSessionsAsync(new BgpSessionFilter { RemoteAs = 4200000001, State = " idle ", Family = BgpAddressFamily.IPv6 });
        await api.ListAllBgpSessionsAsync(new BgpSessionFilter { LocalAs = 65001, LocalAddress = "192.0.2.1", PeerAddress = "2001:db8::1" });

        Assert.Equal(
            new[]
            {
                "bgp",
                "bgp?remote_asn=4200000001&bgp_state=idle&bgp_family=6",
                "bgp?asn=65001&local_address=192.0.2.1&remote_address=2001%3Adb8%3A%3A1",
            },
            server.Requests);
    }

    [Fact]
    public async Task None_refused_and_no_such_route_are_told_apart()
    {
        Assert.Empty(await Api("empty.json").ListAllBgpSessionsAsync());
        Assert.Empty(await Api("empty.json").ListAllOspfNeighboursAsync());

        // These two say "none" with an error.
        Assert.Empty(await Api("ospfv3-none.json", HttpStatusCode.InternalServerError).ListAllOspfv3NeighboursAsync());
        Assert.Empty(await Api("vrf-none.json", HttpStatusCode.NotFound).ListAllVrfsAsync());

        Func<IRoutingApi, Task>[] calls =
        [
            api => api.ListAllBgpSessionsAsync(),
            api => api.ListAllOspfNeighboursAsync(),
            api => api.ListAllOspfv3NeighboursAsync(),
            api => api.ListAllVrfsAsync(),
        ];
        foreach (var call in calls)
        {
            var refused = await Assert.ThrowsAsync<LibreNmsApiException>(() => call(Api("forbidden.json", HttpStatusCode.Forbidden)));
            Assert.True(refused.IsPermissionDenied);

            var missing = await Assert.ThrowsAsync<LibreNmsApiException>(() => call(Api("route-missing.json", HttpStatusCode.NotFound)));
            Assert.False(missing.IsPermissionDenied);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
    }

    [Theory]
    [InlineData("established", "start", 86400, RoutingCondition.Healthy)]
    [InlineData("established", "start", 3600, RoutingCondition.Healthy)]
    [InlineData("established", "start", 3599, RoutingCondition.Attention)]
    [InlineData("established", "start", 0, RoutingCondition.Healthy)] // the platform doesn't say how long
    [InlineData("idle", "start", 0, RoutingCondition.Down)]
    [InlineData("active", "running", 120, RoutingCondition.Down)]
    [InlineData("idle", "stop", 0, RoutingCondition.ShutDown)]
    public void A_sessions_state_says_whether_it_needs_attention(string state, string admin, long seconds, RoutingCondition expected)
    {
        var session = new BgpSession { State = state, AdminStatus = admin, EstablishedSeconds = seconds };

        Assert.Equal(expected, RoutingFleet.Evaluate(session, new Device { Status = true }));
        Assert.Equal(expected, RoutingFleet.Evaluate(session, null));
    }

    [Theory]
    [InlineData("full", RoutingCondition.Healthy)]
    [InlineData("twoWay", RoutingCondition.Healthy)]
    [InlineData("exchangeStart", RoutingCondition.Attention)]
    [InlineData("init", RoutingCondition.Attention)]
    [InlineData("down", RoutingCondition.Down)]
    [InlineData(null, RoutingCondition.Down)]
    public void So_does_a_neighbours(string? state, RoutingCondition expected)
    {
        Assert.Equal(expected, RoutingFleet.Evaluate(new OspfNeighbour { State = state }, new Device { Status = true }));
        Assert.Equal(expected, RoutingFleet.Evaluate(new Ospfv3Neighbour { State = state }, null));
    }

    [Fact]
    public void A_device_that_isnt_answering_or_polled_has_only_old_states()
    {
        var up = new BgpSession { State = "established", AdminStatus = "start", EstablishedSeconds = 86400 };
        var stopped = new BgpSession { State = "idle", AdminStatus = "stop" };
        var down = new Device { Status = false };
        var disabled = new Device { Status = false, Disabled = true };

        Assert.Equal(RoutingCondition.DeviceDown, RoutingFleet.Evaluate(up, down));
        Assert.Equal(RoutingCondition.DeviceDown, RoutingFleet.Evaluate(new OspfNeighbour { State = "full" }, down));
        Assert.Equal(RoutingCondition.ShutDown, RoutingFleet.Evaluate(stopped, down));
        Assert.Equal(RoutingCondition.NotMonitored, RoutingFleet.Evaluate(up, disabled));
        Assert.Equal(RoutingCondition.NotMonitored, RoutingFleet.Evaluate(new Ospfv3Neighbour { State = "down" }, disabled));
    }

    [Fact]
    public void A_device_with_no_status_isnt_taken_to_be_down()
    {
        var unknown = new Device();

        Assert.Equal(RoutingCondition.Down, RoutingFleet.Evaluate(new BgpSession { State = "idle", AdminStatus = "start" }, unknown));
        Assert.Equal(RoutingCondition.Attention, RoutingFleet.Evaluate(new OspfNeighbour { State = "init" }, unknown));
        Assert.Equal(RoutingCondition.Down, RoutingFleet.Evaluate(new Ospfv3Neighbour { State = "down" }, unknown));
    }

    [Fact]
    public void Problems_come_first_and_leave_out_what_isnt_routings_fault()
    {
        Assert.Equal(
            new[] { RoutingCondition.Down, RoutingCondition.Attention },
            Enum.GetValues<RoutingCondition>().Order().Where(RoutingFleet.IsProblem));
        Assert.Equal(RoutingCondition.Down, Enum.GetValues<RoutingCondition>().Min());
    }

    [Fact]
    public async Task The_example_network_has_every_kind_with_something_wrong()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = Demo(transport);

        var devices = (await client.Devices.ListAsync()).ToDictionary(d => d.DeviceId);
        var ports = (await client.Ports.ListAllNamesAsync()).ToDictionary(p => p.PortId);
        var bgp = await client.Routing.ListAllBgpSessionsAsync();
        var ospf = await client.Routing.ListAllOspfNeighboursAsync();
        var ospfv3 = await client.Routing.ListAllOspfv3NeighboursAsync();
        var vrfs = await client.Routing.ListAllVrfsAsync();

        var conditions = bgp.Select(s => RoutingFleet.Evaluate(s, devices[s.DeviceId])).ToHashSet();
        Assert.Superset(new HashSet<RoutingCondition> { RoutingCondition.Down, RoutingCondition.Attention, RoutingCondition.DeviceDown, RoutingCondition.Healthy, RoutingCondition.ShutDown }, conditions);
        Assert.Contains(ospf, n => RoutingFleet.Evaluate(n, devices[n.DeviceId]) == RoutingCondition.Attention);
        Assert.All(ospf, n => Assert.Equal(n.DeviceId, ports[n.PortId!.Value].DeviceId));
        Assert.NotEmpty(ospfv3);
        Assert.All(ospfv3, n => Assert.StartsWith("fe80::", RoutingText.Address(n.Address)));

        // Every VRF has the interfaces its ports say, and the sessions in one name it.
        Assert.All(vrfs, v => Assert.Contains(ports.Values, p => p.IfVrf == v.Id && p.DeviceId == v.DeviceId));
        Assert.All(bgp.Where(s => s.VrfId is not null), s => Assert.Contains(vrfs, v => v.Id == s.VrfId && v.DeviceId == s.DeviceId));
    }

    [Fact]
    public async Task The_example_network_answers_for_one_device_and_for_a_filter()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = Demo(transport);
        var all = await client.Routing.ListAllBgpSessionsAsync();
        var edge = (await client.Devices.ListAsync()).Single(d => d.SysName == "edge-rtr-01").DeviceId;
        var printer = (await client.Devices.ListAsync()).Single(d => d.SysName == "printer-2f").DeviceId;

        Assert.Equal(all.Count(s => s.DeviceId == edge), (await client.Routing.ListBgpSessionsAsync(edge)).Count);
        Assert.Empty(await client.Routing.ListVrfsAsync(printer));
        Assert.Empty(await client.Routing.ListOspfv3NeighboursAsync(printer));

        var v6 = Assert.Single(await client.Routing.ListAllBgpSessionsAsync(new BgpSessionFilter { Family = BgpAddressFamily.IPv6 }));
        Assert.Equal(v6.Id, Assert.Single(await client.Routing.ListAllBgpSessionsAsync(new BgpSessionFilter { PeerAddress = v6.PeerAddressText })).Id);
        Assert.Equal(
            all.Where(s => s.IsEstablished).Select(s => s.Id),
            (await client.Routing.ListAllBgpSessionsAsync(new BgpSessionFilter { State = "established" })).Select(s => s.Id));
        Assert.Contains(all, s => s.IsEstablished);
    }

    private static LibreNmsClient Demo(LibreNmsTransport transport)
    {
        var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder().Connection());
        return client;
    }

    private static IRoutingApi Api(string file, HttpStatusCode status = HttpStatusCode.OK)
        => new LibreNmsResourceApis(new LibreNmsFixtureServer().Serve(string.Empty, Fixtures + file, status)).Routing;
}
