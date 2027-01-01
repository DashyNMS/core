using System.Net;
using System.Text.Json;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Creating and changing device groups, by rule or by device (#220).</summary>
public class DeviceGroupWriteTests
{
    private const string Fixtures = "26.12.2/groups/";

    [Fact]
    public async Task A_dynamic_groups_rules_are_read_and_written_back_the_same()
    {
        var groups = await Api(Server("devicegroups", "list.json")).ListAsync();
        var rules = DeviceGroupRules.Parse(groups[0].Rules)!;

        Assert.True(groups[0].IsDynamic);
        Assert.False(groups[1].IsDynamic);
        Assert.Equal("OR", rules.Condition);
        Assert.Equal("devices.purpose", rules.Rules![1].Rules![1].Field);
        Assert.Equal(
            """{"condition":"OR","rules":[{"id":"devices.os","field":"devices.os","type":"string","input":"text","operator":"in","value":"ios,iosxe","valid":true},{"condition":"AND","rules":[{"id":"devices.type","field":"devices.type","type":"string","input":"text","operator":"equal","value":"network","valid":true},{"id":"devices.purpose","field":"devices.purpose","type":"string","input":"text","operator":"is_null","value":null,"valid":true}],"value":null,"valid":true}],"value":null,"valid":true}""",
            DeviceGroupRules.ToJson(rules));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"condition":"XOR","rules":[]}""")]
    [InlineData("""{"condition":"AND","rules":[null]}""")]
    [InlineData("""{"condition":"AND","rules":[{"field":"devices.os"}]}""")]
    [InlineData("""{"rules":[{"field":"devices.os","operator":"equal","value":"ios"}]}""")]
    public void Rules_that_cant_be_read_in_full_arent_offered_for_editing(string? json)
        => Assert.Null(DeviceGroupRules.Parse(json));

    /// <summary>LibreNMS splits these itself; an array matches nothing and a space adds an empty value.</summary>
    [Theory]
    [InlineData("in")]
    [InlineData("not_in")]
    public void A_list_is_sent_as_one_string(string op)
    {
        var fromArray = Group(Leaf("devices.os", op, AlertConditionNode.ArrayValue(["ios", " iosxe "])));
        var fromText = Group(Leaf("devices.os", op, "ios, iosxe"));

        Assert.Contains("\"value\":\"ios,iosxe\"", DeviceGroupRules.ToJson(fromArray), StringComparison.Ordinal);
        Assert.Equal(DeviceGroupRules.ToJson(fromArray), DeviceGroupRules.ToJson(fromText));
        Assert.Equal(2, fromArray.Rules![0].ValueList.Count);
    }

    [Fact]
    public void Between_stays_a_pair()
        => Assert.Contains("\"value\":[\"1\",\"5\"]", DeviceGroupRules.ToJson(Group(Leaf("devices.device_id", "between", AlertConditionNode.ArrayValue(["1", "5"])))), StringComparison.Ordinal);

    [Fact]
    public void Groups_arent_offered_the_alert_macros()
    {
        var fields = DeviceGroupRules.FieldGroups(new Version(26, 12, 2));

        Assert.Contains(fields, g => g.Name == "devices");
        Assert.DoesNotContain(fields, g => g.Name == "macros");
    }

    [Fact]
    public async Task Creating_sends_the_rules_as_a_string_and_returns_the_id()
    {
        var server = Server("devicegroups", "created.json");

        Assert.Equal(16, await Api(server).CreateDynamicAsync("Switches", null, Ios));

        Assert.Equal(["POST devicegroups"], server.Requests);
        var body = Body(server);
        Assert.Equal(["desc", "name", "rules", "type"], Names(body));
        Assert.Equal(("Switches", "", "dynamic"), (body.GetProperty("name").GetString(), body.GetProperty("desc").GetString(), body.GetProperty("type").GetString()));
        Assert.Equal(DeviceGroupRules.ToJson(Ios), body.GetProperty("rules").GetString());
    }

    /// <summary>LibreNMS refuses a group its own name, and a null description.</summary>
    [Fact]
    public async Task An_unchanged_name_isnt_sent_for_either_kind()
    {
        var server = Server("devicegroups/", "updated.json");

        await Api(server).UpdateDynamicAsync(Dynamic, "Switches", null, Ios);
        await Api(server).UpdateAsync("Site A", "Site A", null, [1, 2]);
        await Api(server).UpdateDynamicAsync(Dynamic, "All switches", "x", Ios);
        await Api(server).UpdateAsync("Site A", "Site B", "x", []);

        Assert.Equal(["PATCH devicegroups/16", "PATCH devicegroups/Site%20A", "PATCH devicegroups/16", "PATCH devicegroups/Site%20A"], server.Requests);
        Assert.Equal(["desc", "rules", "type"], Names(Body(server, 0)));
        Assert.Equal(["desc", "devices", "type"], Names(Body(server, 1)));
        Assert.Equal("", Body(server, 1).GetProperty("desc").GetString());
        Assert.Equal("All switches", Body(server, 2).GetProperty("name").GetString());
        Assert.Equal("Site B", Body(server, 3).GetProperty("name").GetString());
        Assert.Equal(0, Body(server, 3).GetProperty("devices").GetArrayLength());
    }

    [Fact]
    public async Task Rules_can_be_left_as_they_are()
    {
        var server = Server("devicegroups/16", "updated.json");

        await Api(server).UpdateDynamicAsync(Dynamic, "Renamed", "x", null);

        Assert.Equal(["desc", "name"], Names(Body(server)));
    }

    [Fact]
    public async Task Rules_that_would_match_every_device_are_refused_before_asking()
    {
        var server = new LibreNmsFixtureServer();
        foreach (var rules in new[] { Group(), Group(Leaf("devices.os", "equal", "ios"), Group()), Leaf("devices.os", "equal", "ios") })
        {
            Assert.False(DeviceGroupRules.IsComplete(rules));
            await Assert.ThrowsAsync<ArgumentException>(() => Api(server).CreateDynamicAsync("x", null, rules));
            await Assert.ThrowsAsync<ArgumentException>(() => Api(server).UpdateDynamicAsync(Dynamic, "x", null, rules));
        }

        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Members_are_added_and_taken_out_without_sending_the_rest()
    {
        var server = Server("devicegroups/18/devices", "updated.json");

        await Api(server).AddDevicesAsync(18, [4, 5, 4]);
        await Api(server).RemoveDevicesAsync(18, [4]);
        await Api(server).AddDevicesAsync(18, []);
        await Api(server).RemoveDevicesAsync(18, []);

        Assert.Equal(["POST devicegroups/18/devices", "DELETE devicegroups/18/devices"], server.Requests);
        Assert.Equal(["""{"devices":[4,5]}""", """{"devices":[4]}"""], server.Bodies);
    }

    [Fact]
    public async Task No_groups_a_refusal_and_a_missing_route_are_told_apart()
    {
        Assert.Empty(await Api(Server("devicegroups", "none.json", HttpStatusCode.NotFound)).ListAsync());
        Assert.Empty(await Api(Server("devices/3/groups", "none.json", HttpStatusCode.NotFound)).ListForDeviceAsync(3));

        var refused = await Assert.ThrowsAsync<LibreNmsApiException>(() => Api(Server("devicegroups", "forbidden.json", HttpStatusCode.Forbidden)).CreateDynamicAsync("x", null, Ios));
        var missing = await Assert.ThrowsAsync<LibreNmsApiException>(() => Api(Server("devicegroups", "route-missing.json", HttpStatusCode.NotFound)).ListAsync());
        var gone = await Assert.ThrowsAsync<LibreNmsApiException>(() => Api(Server("devicegroups/16", "gone.json", HttpStatusCode.NotFound)).UpdateDynamicAsync(Dynamic, "x", null, Ios));

        Assert.True(refused.IsPermissionDenied);
        Assert.Equal((HttpStatusCode.NotFound, "This API route doesn't exist."), (missing.StatusCode, missing.ServerMessage));
        Assert.Equal((HttpStatusCode.NotFound, "Device group 16 not found"), (gone.StatusCode, gone.ServerMessage));
    }

    [Fact]
    public async Task What_LibreNMS_says_is_wrong_reaches_the_user()
    {
        using var server = new ApiPermissionsTests.RefusingLibreNms(422, "Unprocessable Content", await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LibreNMS", Fixtures, "invalid.json")));
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance) { RetryTransientFailures = false };
        transport.Configure(new LibreNmsConnection(new Uri($"http://127.0.0.1:{server.Port}/"), "token", timeoutSeconds: 5));

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(() => new DeviceGroupsApi(transport).CreateDynamicAsync("Switches", null, Ios));

        Assert.Equal("The name has already been taken. The desc field must be a string.", ex.ToUserMessage());
    }

    [Fact]
    public void Each_write_by_id_maps_to_its_permission()
    {
        Assert.Equal(ApiPermission.CreateGroups, ApiPermissions.For(HttpMethod.Post, "devicegroups"));
        Assert.Equal(ApiPermission.EditGroups, ApiPermissions.For(HttpMethod.Patch, "devicegroups/16"));
        Assert.Equal(ApiPermission.EditGroups, ApiPermissions.For(HttpMethod.Post, "devicegroups/16/devices"));
        Assert.Equal(ApiPermission.EditGroups, ApiPermissions.For(HttpMethod.Delete, "devicegroups/16/devices"));
    }

    [Fact]
    public async Task The_example_network_keeps_groups_and_runs_their_rules()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder().Connection());
        var api = client.DeviceGroups;
        var devices = await client.Devices.ListAsync();

        var id = (await api.CreateDynamicAsync("Cisco", null, Group(Leaf("devices.os", "begins_with", "ios"))))!.Value;
        Assert.Equal(devices.Where(d => d.Os!.StartsWith("ios", StringComparison.Ordinal)).Select(d => d.DeviceId), await api.GetMemberDeviceIdsAsync(id));
        Assert.NotEmpty(await api.GetMemberDeviceIdsAsync(id));

        var created = (await api.ListAsync()).Single(g => g.Id == id);
        await api.UpdateDynamicAsync(created, "Wireless kit", "x", Group(Leaf("devices.type", "equal", "WIRELESS"), Leaf("devices.status", "equal", "1")));
        var changed = (await api.ListAsync()).Single(g => g.Id == id);
        Assert.Equal(("Wireless kit", "x", true), (changed.Name, changed.Description, changed.IsDynamic));
        Assert.Equal("devices.status", DeviceGroupRules.Parse(changed.Rules)!.Rules![1].Field);
        Assert.Equal(devices.Where(d => d.Type == "wireless" && d.ReportedStatus == true).Select(d => d.DeviceId), await api.GetMemberDeviceIdsAsync(id));

        var taken = await Assert.ThrowsAsync<LibreNmsApiException>(() => api.CreateDynamicAsync("core NETWORK", null, Ios));
        Assert.Equal("The name has already been taken.", taken.ServerMessage);

        var core = (await api.ListAsync()).Single(g => g.Name == "Core network");
        var members = await api.GetMemberDeviceIdsAsync(core.Id);
        var other = devices.First(d => !members.Contains(d.DeviceId)).DeviceId;
        await api.AddDevicesAsync(core.Id, [other]);
        await api.RemoveDevicesAsync(core.Id, [members[0]]);
        Assert.Equal([.. members.Skip(1), other], await api.GetMemberDeviceIdsAsync(core.Id));
        await api.UpdateAsync(core.Name, core.Name, null, []);
        Assert.Empty(await api.GetMemberDeviceIdsAsync(core.Id));
        await Assert.ThrowsAsync<LibreNmsApiException>(() => api.AddDevicesAsync(id, [other]));

        foreach (var op in new[] { "regex", "not_regex" })
        {
            var broken = (await api.CreateDynamicAsync(op, null, Group(Leaf("devices.os", op, "("))))!.Value;
            Assert.Empty(await api.GetMemberDeviceIdsAsync(broken));
        }

        foreach (var group in await api.ListAsync())
        {
            await api.DeleteAsync(group.Name);
        }

        Assert.Empty(await api.ListAsync());
    }

    [Fact]
    public async Task The_example_network_wants_one_port_to_meet_every_port_condition()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder().Connection());
        var ports = (await client.Ports.ListAllNamesAsync()).GroupBy(p => p.DeviceId).First(g => g.Count() > 1);
        var (one, other) = (ports.ElementAt(0).IfName!, ports.ElementAt(1).IfName!);

        async Task<IReadOnlyList<int>> Members(string name, string condition)
        {
            var rules = new AlertConditionNode { Condition = condition, Rules = [Leaf("ports.ifName", "equal", one), Leaf("ports.ifName", "equal", other)] };
            return await client.DeviceGroups.GetMemberDeviceIdsAsync((await client.DeviceGroups.CreateDynamicAsync(name, null, rules))!.Value);
        }

        Assert.Empty(await Members("Both", "AND"));
        Assert.Contains(ports.Key, await Members("Either", "OR"));
    }

    private static readonly AlertConditionNode Ios = Group(Leaf("devices.os", "equal", "ios"));

    private static DeviceGroup Dynamic => new() { Id = 16, Name = "Switches", Type = "dynamic" };

    private static AlertConditionNode Group(params AlertConditionNode[] rules) => new() { Condition = "AND", Rules = [.. rules] };

    private static AlertConditionNode Leaf(string field, string op, System.Text.Json.Nodes.JsonNode? value)
        => new() { Id = field, Field = field, Type = "string", Input = "text", Operator = op, Value = value };

    private static JsonElement Body(LibreNmsFixtureServer server, int at = 0) => JsonSerializer.Deserialize<JsonElement>(server.Bodies[at]);

    private static IEnumerable<string> Names(JsonElement body) => body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal);

    private static LibreNmsFixtureServer Server(string prefix, string file, HttpStatusCode status = HttpStatusCode.OK)
        => new LibreNmsFixtureServer().Serve(prefix, Fixtures + file, status);

    private static IDeviceGroupsApi Api(LibreNmsFixtureServer server) => new LibreNmsResourceApis(server).DeviceGroups;
}
