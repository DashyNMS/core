using System.Net;
using System.Text.RegularExpressions;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Reading, creating and filling port groups, and drawing their combined traffic (#207).</summary>
public class PortGroupTests
{
    private const string Fixtures = "26.12.2/port-groups/";

    private static readonly LibreNmsApiException Crashed = new("x", HttpStatusCode.InternalServerError, "Server Error");

    [Fact]
    public async Task Groups_and_their_ports_are_read_by_id()
    {
        var server = Server("port_groups/3?full=1", "ports.json").Serve("port_groups/3", Fixtures + "ids.json").Serve("port_groups", Fixtures + "list.json");
        var api = Api(server);

        var groups = await api.ListAsync();
        Assert.Equal([(3, "Uplinks", "Every switch's way out"), (4, "2026", ""), (5, "Transit", null)], groups.Select(g => (g.Id, g.Name, g.Description)));

        var ports = await api.GetPortsAsync(3);
        Assert.Equal([(101, 11, 1250000d, false), (205, 12, 0d, true)], ports.Select(p => (p.PortId, p.DeviceId, p.IfInOctetsRate ?? -1, p.Ignore)));

        Assert.Equal([101, 205], await api.GetPortIdsAsync(3));
        Assert.Equal(["port_groups", "port_groups/3?full=1", "port_groups/3"], server.Requests);
    }

    [Fact]
    public async Task None_a_refusal_a_group_that_has_gone_and_a_missing_route_are_told_apart()
    {
        Assert.Empty(await Api(Server("port_groups", "none.json", HttpStatusCode.NotFound)).ListAsync());
        Assert.Empty(await Api(Server("port_groups/3", "no-ports.json", HttpStatusCode.NotFound)).GetPortsAsync(3));
        Assert.Empty(await Api(Server("port_groups/3", "no-ports.json", HttpStatusCode.NotFound)).GetPortIdsAsync(3));

        async Task<LibreNmsApiException> Fails(string file, HttpStatusCode status, Func<IPortGroupsApi, Task> call)
            => await Assert.ThrowsAsync<LibreNmsApiException>(() => call(Api(Server("port_groups", file, status))));

        Assert.True((await Fails("forbidden.json", HttpStatusCode.Forbidden, a => a.ListAsync())).IsPermissionDenied);
        Assert.True((await Fails("refused-group.json", HttpStatusCode.Forbidden, a => a.GetPortsAsync(3))).IsPermissionDenied);
        Assert.Equal("Port group not found", (await Fails("gone.json", HttpStatusCode.NotFound, a => a.GetPortsAsync(3))).ServerMessage);
        Assert.Equal("Port Group ID 3 not found", (await Fails("gone-write.json", HttpStatusCode.NotFound, a => a.RemovePortsAsync(3, [101]))).ServerMessage);
        Assert.Equal(HttpStatusCode.NotFound, (await Fails("route-missing.json", HttpStatusCode.NotFound, a => a.ListAsync())).StatusCode);
    }

    [Fact]
    public async Task A_group_that_cant_be_read_is_left_out_of_every_groups_ports()
    {
        var server = Server("port_groups/3", "ids.json")
            .Serve("port_groups/4", Fixtures + "refused-group.json", HttpStatusCode.Forbidden)
            .Serve("port_groups/5", Fixtures + "gone.json", HttpStatusCode.NotFound);

        var ports = await Api(server).GetPortIdsByGroupAsync([new() { Id = 3 }, new() { Id = 4 }, new() { Id = 5 }]);

        Assert.Equal([101, 205], Assert.Single(ports).Value);

        var failing = Server("port_groups/3", "forbidden.json", HttpStatusCode.InternalServerError);
        await Assert.ThrowsAsync<LibreNmsApiException>(() => Api(failing).GetPortIdsByGroupAsync([new() { Id = 3 }]));
    }

    /// <summary>LibreNMS reads the description without checking it was sent.</summary>
    [Fact]
    public async Task Creating_always_sends_a_description()
    {
        var server = Server("port_groups", "created.json");

        Assert.Equal(6, await Api(server).CreateAsync("Access points", null));

        Assert.Equal(["POST port_groups"], server.Requests);
        Assert.Equal(["""{"name":"Access points","desc":""}"""], server.Bodies);
    }

    /// <summary>LibreNMS fails the whole request over a port that's already in the group.</summary>
    [Fact]
    public async Task Adding_sends_only_the_ports_that_are_new()
    {
        var server = Server("port_groups/3/assign", "assigned.json").Serve("port_groups/3", Fixtures + "ids.json");

        Assert.Equal([301], await Api(server).AddPortsAsync(3, [101, 301, 301]));
        Assert.Empty(await Api(server).AddPortsAsync(3, [205]));
        Assert.Empty(await Api(server).AddPortsAsync(3, []));

        Assert.Equal(["port_groups/3", "POST port_groups/3/assign", "port_groups/3"], server.Requests);
        Assert.Equal(["""{"port_ids":[301]}"""], server.Bodies);
    }

    [Fact]
    public async Task Removing_sends_only_those_ports()
    {
        var server = Server("port_groups/3/remove", "assigned.json");

        await Api(server).RemovePortsAsync(3, [101, 101]);
        await Api(server).RemovePortsAsync(3, []);

        Assert.Equal(["POST port_groups/3/remove"], server.Requests);
        Assert.Equal(["""{"port_ids":[101]}"""], server.Bodies);
    }

    [Theory]
    [InlineData("port_groups", ApiPermission.CreatePortGroups)]
    [InlineData("port_groups/3/assign", ApiPermission.EditPortGroups)]
    [InlineData("port_groups/3/remove", ApiPermission.EditPortGroups)]
    public void Each_write_has_its_permission(string url, ApiPermission permission)
    {
        Assert.Equal(permission, ApiPermissions.For(HttpMethod.Post, url));
        Assert.Null(ApiPermissions.For(HttpMethod.Get, url));
    }

    /// <summary>LibreNMS fixed the others in 26.10 and this one in 26.12.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("26.9.1", true)]
    [InlineData("26.11.0", true)]
    [InlineData("26.12.0", false)]
    public void Only_an_older_servers_500_means_only_admins_can_add_ports(string? version, bool refusal)
    {
        var permissions = new ApiPermissions();
        permissions.NoteServerVersion(version is null ? null : Version.Parse(version));

        Assert.Equal(refusal, permissions.IsCrashedPermissionCheckOnThisServer(HttpMethod.Post, "port_groups/3/assign", Crashed));
        Assert.False(permissions.IsCrashedPermissionCheckOnThisServer(HttpMethod.Post, "port_groups", Crashed));
    }

    [Fact]
    public async Task The_example_network_keeps_port_groups_and_draws_them()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder().Connection());
        var api = client.PortGroups;

        var groups = await api.ListAsync();
        var members = await api.GetPortIdsByGroupAsync(groups);
        Assert.Equal(groups.Count, members.Count);
        Assert.Contains(members.Values, ids => ids.Count == 0);
        var uplinks = await api.GetPortsAsync(groups.Single(g => g.Name == "Uplinks").Id);
        Assert.Contains(uplinks, p => p.IfOperStatus == "down");
        Assert.True(uplinks.Select(p => p.DeviceId).Distinct().Count() > 1);
        Assert.Contains("In", (await client.Graphs.GetImageAsync(new GraphImageRequest(GraphTarget.Ports(uplinks.Select(p => p.PortId)), GraphTimeRange.LastDay, 600, 200))).Svg, StringComparison.Ordinal);

        // Ports that are all down draw both lines along the axis, 34 up from the bottom.
        var down = await client.Graphs.GetImageAsync(new GraphImageRequest(GraphTarget.Ports(uplinks.Where(p => p.IfOperStatus == "down").Select(p => p.PortId)), GraphTimeRange.LastDay, 600, 200));
        var lines = Regex.Matches(down.Svg, "<path[^>]*stroke-linecap[^>]* d=\"([^\"]+)\"");
        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.Equal("166", Assert.Single(Regex.Matches(l.Groups[1].Value, @"[\d.]+[ ,]([\d.]+)").Select(m => m.Groups[1].Value).Distinct())));

        var id = (await api.CreateAsync("Access points", null))!.Value;
        Assert.Equal("The name has already been taken.", (await Assert.ThrowsAsync<LibreNmsApiException>(() => api.CreateAsync("access POINTS", "x"))).ServerMessage);
        Assert.Empty(await api.GetPortsAsync(id));
        Assert.Equal([1, 2], await api.AddPortsAsync(id, [1, 2]));
        Assert.Equal([3], await api.AddPortsAsync(id, [2, 3]));
        await api.RemovePortsAsync(id, [1]);
        Assert.Equal([2, 3], await api.GetPortIdsAsync(id));
        Assert.Equal("Port group not found", (await Assert.ThrowsAsync<LibreNmsApiException>(() => api.GetPortsAsync(99))).ServerMessage);
    }

    private static PortGroupsApi Api(LibreNmsFixtureServer server) => new(server);

    private static LibreNmsFixtureServer Server(string prefix, string file, HttpStatusCode status = HttpStatusCode.OK)
        => new LibreNmsFixtureServer().Serve(prefix, Fixtures + file, status);
}
