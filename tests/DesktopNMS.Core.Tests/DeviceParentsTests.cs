using System.Net;
using System.Text.Json;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Json;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Topology;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Reading, setting and removing a device's parents (#219).</summary>
public class DeviceParentsTests
{
    private const string Fixtures = "26.12.2/parents/";

    [Fact]
    public async Task The_device_list_carries_every_parents_id()
    {
        var devices = await Api(Server("devices", "devices.json")).ListAsync();

        Assert.Empty(devices[0].ParentIds!);
        Assert.Equal([1, 2], devices[2].ParentIds!);
    }

    [Fact]
    public async Task A_single_device_doesnt_say_so_its_parents_are_unknown()
        => Assert.Null((await Api(Server("devices/3", "one-device.json")).GetAsync("3"))!.ParentIds);

    [Fact]
    public async Task One_devices_parents_are_read_through_the_list()
    {
        var server = Server("devices?type=device_id&query=3", "one-from-list.json");

        Assert.Equal([1, 2], (await Api(server).GetParentIdsAsync(3))!);
        Assert.Null(await Api(Server("devices?", "empty.json")).GetParentIdsAsync(3));
    }

    [Theory]
    [InlineData("null", new int[0])]
    [InlineData("\"\"", new int[0])]
    [InlineData("\"7\"", new[] { 7 })]
    [InlineData("7", new[] { 7 })]
    [InlineData("\"7, 8,7,x,0\"", new[] { 7, 8 })]
    [InlineData("{}", new int[0])]
    public void Parent_ids_read_in_every_shape(string json, int[] expected)
        => Assert.Equal(expected, JsonSerializer.Deserialize<Device>("{\"device_id\":1,\"dependency_parent_id\":" + json + "}", LibreNmsJson.Options)!.ParentIds!);

    [Fact]
    public void Unknown_none_and_some_survive_a_round_trip()
    {
        foreach (var parents in new IReadOnlyList<int>?[] { null, [], [7, 8] })
        {
            var json = JsonSerializer.Serialize(new Device { DeviceId = 1, ParentIds = parents }, LibreNmsJson.Options);
            Assert.Equal(parents, JsonSerializer.Deserialize<Device>(json, LibreNmsJson.Options)!.ParentIds);
        }
    }

    [Fact]
    public async Task Setting_none_removes_them_all()
    {
        var server = Server("devices/3/parents", "removed.json");

        await Api(server).SetParentsAsync(3, []);

        Assert.Equal(["DELETE devices/3/parents"], server.Requests);
    }

    [Fact]
    public async Task Removing_none_of_them_asks_for_nothing()
    {
        var server = new LibreNmsFixtureServer();

        await Api(server).RemoveParentsAsync(3, []);

        Assert.Empty(server.Requests);
    }

    /// <summary>LibreNMS reads a lone "0" as no list at all, and would remove every parent.</summary>
    [Fact]
    public async Task Removing_an_id_that_cant_exist_is_refused_before_asking()
    {
        var server = new LibreNmsFixtureServer();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Api(server).RemoveParentsAsync(3, [0]));

        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task A_device_cant_be_its_own_parent()
    {
        var server = new LibreNmsFixtureServer();

        await Assert.ThrowsAsync<ArgumentException>(() => Api(server).SetParentsAsync(3, [1, 3]));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Removing_what_isnt_there_succeeds_but_other_errors_dont()
    {
        await Api(Server("devices/3/parents", "nothing-removed.json", HttpStatusCode.BadRequest)).RemoveParentsAsync(3);

        var unknown = Api(Server("devices/3/parents", "unknown-parent.json", HttpStatusCode.BadRequest));
        await Assert.ThrowsAsync<LibreNmsApiException>(() => unknown.RemoveParentsAsync(3, [99]));
        await Assert.ThrowsAsync<LibreNmsApiException>(() => unknown.SetParentsAsync(3, [99]));
    }

    [Fact]
    public async Task A_refusal_and_a_missing_route_are_told_apart()
    {
        var refused = await Assert.ThrowsAsync<LibreNmsApiException>(() => Api(Server("devices/3/parents", "forbidden.json", HttpStatusCode.Forbidden)).SetParentsAsync(3, [1]));
        var missing = await Assert.ThrowsAsync<LibreNmsApiException>(() => Api(Server("devices/3/parents", "route-missing.json", HttpStatusCode.NotFound)).RemoveParentsAsync(3));

        Assert.True(refused.IsPermissionDenied);
        Assert.False(missing.IsPermissionDenied);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Each_write_maps_to_editing_devices()
    {
        Assert.Equal(ApiPermission.EditDevices, ApiPermissions.For(HttpMethod.Post, "devices/3/parents"));
        Assert.Equal(ApiPermission.EditDevices, ApiPermissions.For(HttpMethod.Delete, "devices/3/parents"));

        // One device refused leaves the others alone.
        var refused = await Assert.ThrowsAsync<LibreNmsApiException>(() => Api(Server("devices/3/parents", "forbidden-device.json", HttpStatusCode.Forbidden)).SetParentsAsync(3, [1]));
        var permissions = new ApiPermissions();
        permissions.Learn(HttpMethod.Post, "devices/3/parents", refused);
        Assert.False(permissions.IsRefused(ApiPermission.EditDevices));
        Assert.True(permissions.IsRefusedFor(HttpMethod.Delete, "devices/3/parents"));
        Assert.False(permissions.IsRefusedFor(HttpMethod.Post, "devices/4/parents"));
    }

    [Fact]
    public async Task The_example_network_answers_every_call()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder().Connection());
        var devices = await client.Devices.ListAsync();
        int Id(string name) => devices.Single(d => d.Display == name).DeviceId;
        var dist = Id("dist-sw-01");

        // As LibreNMS does, one device on its own leaves them out.
        Assert.Null((await client.Devices.GetAsync(dist.ToString(System.Globalization.CultureInfo.InvariantCulture)))!.ParentIds);

        var before = (await client.Devices.GetParentIdsAsync(dist))!;
        Assert.Equal([Id("core-sw-01"), Id("core-sw-02")], before);

        await client.Devices.SetParentsAsync(dist, [.. before, Id("edge-fw-01")]);
        await client.Devices.RemoveParentsAsync(dist, [Id("core-sw-02")]);
        Assert.Equal([Id("core-sw-01"), Id("edge-fw-01")], (await client.Devices.GetParentIdsAsync(dist))!);

        await client.Devices.RemoveParentsAsync(dist);
        await client.Devices.RemoveParentsAsync(dist);
        Assert.Empty((await client.Devices.GetParentIdsAsync(dist))!);
        await Assert.ThrowsAsync<LibreNmsApiException>(() => client.Devices.SetParentsAsync(dist, [9999]));
    }

    [Fact]
    public async Task The_example_network_has_an_unreachable_branch_gaps_and_no_loops()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder().Connection());
        var devices = await client.Devices.ListAsync();
        int Id(string name) => devices.Single(d => d.Display == name).DeviceId;

        var dependencies = DeviceDependencies.Build(devices);
        Assert.Equal([Id("edge-rtr-01")], dependencies.Roots);
        Assert.Empty(dependencies.Loops);
        Assert.False(dependencies.IsUnreachable(Id("bristol-rtr-01")));
        Assert.True(dependencies.IsUnreachable(Id("bristol-sw-01")));

        var suggested = ParentSuggester.Suggest(devices, await client.Links.ListAllAsync(), [Id("edge-rtr-01")]).Suggestions;
        var nas = suggested.Single(s => s.DeviceId == Id("nas-01"));
        Assert.Equal((Id("dist-sw-02"), "Gi1/0/1", SuggestionConfidence.High), (nas.ParentId, nas.ParentPort, nas.Confidence));
        Assert.All(suggested, s => Assert.False(s.ReplacesExisting));
    }

    private static LibreNmsFixtureServer Server(string prefix, string file, HttpStatusCode status = HttpStatusCode.OK)
        => new LibreNmsFixtureServer().Serve(prefix, Fixtures + file, status);

    private static IDevicesApi Api(LibreNmsFixtureServer server) => new LibreNmsResourceApis(server).Devices;
}
