using System.Net;
using System.Text.Json;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Devices;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Choosing how ports are matched when adding a device (#222).</summary>
public class AddDeviceTests
{
    private const string Fixtures = "26.12.2/add-device/";

    /// <summary>LibreNMS before 26.11 turns the name into its number; after, it takes only these spellings.</summary>
    [Theory]
    [InlineData(PortAssociationModes.IfIndex, "ifIndex")]
    [InlineData(PortAssociationModes.IfName, "ifName")]
    [InlineData(PortAssociationModes.IfDescr, "ifDescr")]
    [InlineData(PortAssociationModes.IfAlias, "ifAlias")]
    public async Task The_mode_is_sent_by_name(string mode, string sent)
    {
        var server = new LibreNmsFixtureServer().Serve("devices", Fixtures + "added.json");

        var result = await Api(server).AddAsync(new AddDeviceRequest { Hostname = "switch1.example.net", PortAssociationMode = mode });

        Assert.Equal(["POST devices"], server.Requests);
        using var body = JsonDocument.Parse(server.Bodies[0]);
        Assert.Equal(sent, body.RootElement.GetProperty("port_association_mode").GetString());
        Assert.Equal(42, result.DeviceId);
    }

    [Fact]
    public async Task Left_out_it_isnt_sent_so_the_server_uses_its_default()
    {
        var server = new LibreNmsFixtureServer().Serve("devices", Fixtures + "added.json");

        await Api(server).AddAsync(new AddDeviceRequest { Hostname = "switch1.example.net" });

        Assert.Equal("""{"hostname":"switch1.example.net"}""", server.Bodies[0]);
    }

    [Theory]
    [InlineData(403, "Forbidden", "forbidden.json", true)]
    [InlineData(404, "Not Found", "route-missing.json", false)]
    [InlineData(422, "Unprocessable Content", "unknown-mode.json", false)]
    public async Task A_refusal_a_missing_route_and_an_unknown_mode_are_told_apart(int status, string reason, string file, bool refused)
    {
        var answer = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LibreNMS", Fixtures, file));
        using var server = new ApiPermissionsTests.RefusingLibreNms(status, reason, answer);
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance) { RetryTransientFailures = false };
        transport.Configure(new LibreNmsConnection(new Uri($"http://127.0.0.1:{server.Port}/"), "token", timeoutSeconds: 5));

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(() => Api(transport).AddAsync(new AddDeviceRequest { Hostname = "switch1.example.net", PortAssociationMode = "ifname" }));

        Assert.Equal((HttpStatusCode)status, ex.StatusCode);
        Assert.Equal(refused, ex.IsPermissionDenied);
        Assert.Equal(refused, transport.Permissions!.IsRefused(ApiPermission.AddDevices));
        if (status == 422)
        {
            Assert.Equal("The selected port association mode is invalid.", ex.ToUserMessage());
        }
    }

    [Fact]
    public async Task The_example_network_accepts_it()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        transport.Configure(new DemoResponder().Connection());

        var result = await Api(transport).AddAsync(new AddDeviceRequest { Hostname = "switch1.example.net", PortAssociationMode = PortAssociationModes.IfName });

        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void A_mode_is_read_in_any_case()
    {
        Assert.Equal("ifName", PortAssociationModes.Parse(" IFNAME "));
        Assert.Null(PortAssociationModes.Parse("ifSpeed"));
        Assert.Null(PortAssociationModes.Parse(null));
    }

    [Theory]
    [InlineData("v2c")]
    [InlineData("v3")]
    public void A_bulk_row_uses_its_own_mode_then_the_shared_one(string version)
    {
        var shared = new AddDeviceRequest { SnmpVersion = version, PortAssociationMode = PortAssociationModes.IfAlias };
        var rows = BulkDeviceImport.ParseCsv("hostname,port_association_mode\nsw1,ifname\nsw2,\nsw3,ifSpeed\n").Rows;

        Assert.Equal("ifName", BulkDeviceImport.BuildRequest(shared, rows[0]).PortAssociationMode);
        Assert.Equal("ifAlias", BulkDeviceImport.BuildRequest(shared, rows[1]).PortAssociationMode);
        Assert.Equal("port_association_mode must be ifIndex, ifName, ifDescr or ifAlias.", rows[2].Error);
    }

    [Fact]
    public void A_bulk_row_without_SNMP_has_no_mode()
    {
        var shared = new AddDeviceRequest { SnmpVersion = "v2c", PortAssociationMode = PortAssociationModes.IfName };
        var row = BulkDeviceImport.ParseCsv("hostname,snmp_disable\nups1,true\n").Rows[0];

        Assert.Null(BulkDeviceImport.BuildRequest(shared, row).PortAssociationMode);
    }

    private static IDevicesApi Api(ILibreNmsTransport transport) => new LibreNmsResourceApis(transport).Devices;
}
