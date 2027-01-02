using System.Net;
using System.Text.Json;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Json;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Reading, setting and clearing a port's description (#209).</summary>
public class PortDescriptionTests
{
    private const string Route = "ports/101/description";

    [Theory]
    [InlineData("set.json", "Out-of-band management", false)]
    [InlineData("none.json", null, false)]
    [InlineData("cleared.json", null, true)]
    public async Task A_description_none_and_a_cleared_one_are_told_apart(string file, string? text, bool awaiting)
    {
        var server = Server(file);

        Assert.Equal(new PortDescription(text, awaiting), await new PortsApi(server).GetDescriptionAsync(101));
        Assert.Equal(["GET " + Route], server.Requests);
    }

    [Fact]
    public async Task Setting_sends_it_trimmed_and_clearing_sends_an_empty_one()
    {
        var server = Server("updated.json");
        await new PortsApi(server).SetDescriptionAsync(101, "  Uplink to core ");
        await new PortsApi(server).ClearDescriptionAsync(101);

        Assert.Equal(["PATCH " + Route, "PATCH " + Route], server.Requests);
        Assert.Equal(["""{"description":"Uplink to core"}""", """{"description":""}"""], server.Bodies);
    }

    /// <summary>LibreNMS would clear the description, or fail with the same 500 as its permission check.</summary>
    [Fact]
    public async Task What_LibreNMS_cant_store_is_never_sent()
    {
        var server = Server("updated.json");
        var api = new PortsApi(server);

        foreach (var text in new[] { "", "  ", "0", " repoll ", new string('x', PortDescription.MaxLength + 1) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => api.SetDescriptionAsync(101, text));
        }

        Assert.Empty(server.Requests);

        await api.SetDescriptionAsync(101, new string('x', PortDescription.MaxLength));
        await api.SetDescriptionAsync(101, "00");
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData("forbidden.json", HttpStatusCode.Forbidden, true, false)]
    [InlineData("gone.json", HttpStatusCode.BadRequest, false, true)]
    [InlineData("route-missing.json", HttpStatusCode.NotFound, false, false)]
    public async Task A_refusal_a_port_that_has_gone_and_a_missing_route_are_told_apart(string file, HttpStatusCode status, bool refused, bool unavailable)
    {
        var api = new PortsApi(Server(file, status));

        foreach (var call in new Func<Task>[] { () => api.GetDescriptionAsync(101), () => api.SetDescriptionAsync(101, "x"), () => api.ClearDescriptionAsync(101) })
        {
            var ex = await Assert.ThrowsAsync<LibreNmsApiException>(call);
            Assert.Equal((status, refused, unavailable), (ex.StatusCode, ex.IsPermissionDenied, PortDescription.IsPortUnavailable(ex)));
        }
    }

    /// <summary>LibreNMS's port check wants a port the route doesn't give it, so it fails for everyone but admins, on 26.12 too.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("26.9.1")]
    [InlineData("26.12.2")]
    public void A_refused_change_is_remembered_and_a_bare_500_means_only_admins_can(string? version)
    {
        var permissions = new ApiPermissions();
        permissions.NoteServerVersion(version is null ? null : Version.Parse(version));
        var crashed = new LibreNmsApiException("x", HttpStatusCode.InternalServerError, "Server Error");

        Assert.Equal(ApiPermission.EditPorts, ApiPermissions.For(HttpMethod.Patch, Route));
        Assert.Null(ApiPermissions.For(HttpMethod.Get, Route));
        Assert.True(permissions.IsCrashedPermissionCheckOnThisServer(HttpMethod.Patch, Route, crashed));
        Assert.False(permissions.IsCrashedPermissionCheckOnThisServer(HttpMethod.Get, Route, crashed));

        Assert.True(permissions.Learn(HttpMethod.Patch, Route, new LibreNmsApiException("x", HttpStatusCode.Forbidden)));
        Assert.True(permissions.IsRefused(ApiPermission.EditPorts));
        Assert.Equal("Your API token isn't allowed to change port descriptions in LibreNMS.", permissions.Reason(ApiPermission.EditPorts));
    }

    [Fact]
    public void A_ports_row_never_shows_the_placeholder()
    {
        static Port Read(string alias) => JsonSerializer.Deserialize<Port>($$"""{"port_id":101,"ifAlias":{{alias}}}""", LibreNmsJson.Options)!;

        var cleared = Read("\"repoll\"");
        Assert.Equal((null, true), (cleared.IfAlias, cleared.IsDescriptionAwaitingPoll));
        var named = Read("\"Repoll server\"");
        Assert.Equal(("Repoll server", false), (named.IfAlias, named.IsDescriptionAwaitingPoll));
        Assert.Equal((null, false), (Read("null").IfAlias, Read("null").IsDescriptionAwaitingPoll));
    }

    [Fact]
    public async Task The_example_network_keeps_a_description_and_brings_the_devices_back_after_clearing()
    {
        var clock = new Clock();
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder(time: clock).Connection());
        var port = (await client.Ports.ListAllStatusAsync()).First(p => p.IfAlias == "core interconnect");

        await client.Ports.SetDescriptionAsync(port.PortId, "Link to the second core");
        Assert.Equal("Link to the second core", (await client.Ports.GetDescriptionAsync(port.PortId)).Text);
        Assert.Equal("Link to the second core", (await client.Ports.ListForDeviceAsync(port.DeviceId)).Single(p => p.PortId == port.PortId).IfAlias);

        await client.Ports.ClearDescriptionAsync(port.PortId);
        Assert.Equal(new PortDescription(null, true), await client.Ports.GetDescriptionAsync(port.PortId));
        Assert.True((await client.Ports.GetAsync(port.PortId))!.IsDescriptionAwaitingPoll);

        clock.Now += DemoFleet.DescriptionPollTime;
        Assert.Equal(new PortDescription("core interconnect", false), await client.Ports.GetDescriptionAsync(port.PortId));

        Assert.True(PortDescription.IsPortUnavailable(await Assert.ThrowsAsync<LibreNmsApiException>(() => client.Ports.SetDescriptionAsync(999_999, "x"))));
    }

    private static LibreNmsFixtureServer Server(string file, HttpStatusCode status = HttpStatusCode.OK)
        => new LibreNmsFixtureServer().Serve(Route, "26.12.2/port-description/" + file, status);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
