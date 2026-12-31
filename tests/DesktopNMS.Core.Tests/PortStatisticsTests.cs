using System.Net;
using System.Text.Json;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Graphs;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// A port and its counters read on demand from LibreNMS 26.12's
/// ports/{id}?with=statistics (#159, #174), against synthetic responses.
/// </summary>
public class PortStatisticsTests
{
    private const string Dir = "26.12.0/ports/";

    private static (IPortsApi Ports, LibreNmsFixtureServer Server) Serve(string file, HttpStatusCode status = HttpStatusCode.OK)
    {
        var server = new LibreNmsFixtureServer().Serve("ports/", Dir + file, status);
        return (new LibreNmsResourceApis(server).Ports, server);
    }

    [Fact]
    public async Task Every_port_says_whether_it_is_monitored()
    {
        var server = new LibreNmsFixtureServer().Serve("ports?", Dir + "all-ports.json");

        var all = await new LibreNmsResourceApis(server).Ports.ListAllStatusAsync();

        var columns = Assert.Single(server.Requests).Split("columns=")[1].Split(',');
        Assert.Contains("ignore", columns);
        Assert.Contains("disabled", columns);
        Assert.Equal([(false, false), (true, false), (false, true)], all.Select(p => (p.Ignore, p.Disabled)));
    }

    [Fact]
    public async Task Rising_discards_have_a_total_a_change_and_a_rate_and_none_reads_as_zero()
    {
        var (ports, server) = Serve("statistics.json");

        var discards = await ports.GetStatisticsAsync(1005);

        Assert.Equal("ports/1005?with=statistics", Assert.Single(server.Requests));
        Assert.NotNull(discards);
        Assert.Equal(new PortCounter(48_213, 300, 1), discards.Discards.In);
        Assert.True(discards.Discards.In.Increased);
        Assert.Equal(new PortCounter(0, 0, 0), discards.Discards.Out);
        Assert.True(discards.Discards.Out.IsReported);
        Assert.False(discards.Discards.Out.Increased);

        // The same request carries the port's own row and its other counters.
        Assert.Equal("1/1/5", discards.Port.IfName);
        Assert.Equal(1_000_000_000, discards.Port.IfSpeed);
        Assert.Equal(new PortCounter(900, 10, 0), discards.Broadcast.In);
        Assert.Same(PortCounter.Unreported, discards.Broadcast.Out);
        Assert.False(discards.Multicast.IsReported);
    }

    [Fact]
    public async Task A_counter_that_went_backwards_is_a_reset_not_zero_discards()
    {
        var (ports, _) = Serve("statistics-reset.json");

        var discards = (await ports.GetStatisticsAsync(1006))!;

        // LibreNMS stored a change and rate of 0; both are unknown, the total isn't.
        Assert.True(discards.Discards.In.WasReset);
        Assert.Equal(12UL, discards.Discards.In.Total);
        Assert.Null(discards.Discards.In.Change);
        Assert.Null(discards.Discards.In.PerSecond);
        Assert.False(discards.Discards.In.Increased);
        Assert.True(discards.Discards.Out.WasReset);
    }

    [Fact]
    public async Task Counters_past_the_signed_range_are_read_exactly()
    {
        var (ports, _) = Serve("statistics-large.json");

        var discards = (await ports.GetStatisticsAsync(1007))!;

        Assert.Equal(ulong.MaxValue, discards.Discards.In.Total);
        // From the totals, not LibreNMS's delta, which PHP's signed integers saturated.
        Assert.Equal(1_000UL, discards.Discards.In.Change);
        Assert.Equal(9_223_372_036_854_775_808UL, discards.Discards.Out.Total);
        Assert.Equal(0UL, discards.Discards.Out.Change);
    }

    [Fact]
    public async Task A_first_poll_has_totals_but_no_change_yet()
    {
        var (ports, _) = Serve("statistics-first-poll.json");

        var discards = (await ports.GetStatisticsAsync(1008))!;

        Assert.Equal(new PortCounter(0, null, null), discards.Discards.In);
        Assert.True(discards.Discards.IsReported);
        Assert.False(discards.Discards.In.WasReset);
    }

    [Theory]
    [InlineData("statistics-unpolled.json", 1009)]
    [InlineData("statistics-unsupported.json", 1010)]
    public async Task No_statistics_row_or_relationship_is_unreported(string file, int portId)
    {
        var (ports, _) = Serve(file);

        var discards = await ports.GetStatisticsAsync(portId);

        Assert.NotNull(discards);
        Assert.Same(PortCounters.Unreported, discards.Discards);
        Assert.Same(PortCounters.Unreported, discards.Broadcast);
        Assert.False(discards.IsReported);
        Assert.Equal(portId, discards.Port.PortId);
    }

    [Fact]
    public async Task A_port_that_no_longer_exists_is_null()
    {
        var (ports, _) = Serve("port-missing.json");

        Assert.Null(await ports.GetStatisticsAsync(4242));
    }

    [Fact]
    public async Task A_port_this_account_may_not_see_is_a_403()
    {
        var (ports, _) = Serve("forbidden-port.json", HttpStatusCode.Forbidden);

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(() => ports.GetStatisticsAsync(1005));

        Assert.True(ex.IsPermissionDenied);
    }

    [Fact]
    public async Task The_device_port_list_stays_one_request_without_statistics()
    {
        var server = new LibreNmsFixtureServer().Serve("devices/7/ports", Dir + "device-ports.json");

        var list = await new LibreNmsResourceApis(server).Ports.ListForDeviceAsync(7);

        Assert.Single(list);
        var request = Assert.Single(server.Requests);
        Assert.Contains("with=vlans", request, StringComparison.Ordinal);
        Assert.DoesNotContain("statistics", request, StringComparison.Ordinal);
        Assert.DoesNotContain("Discards", request, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_older_ports_api_of_its_own_reports_nothing()
    {
        var statistics = await ((IPortsApi)new OldPorts()).GetStatisticsAsync(1);

        Assert.Equal("1/1/1", statistics!.Port.IfName);
        Assert.False(statistics.IsReported);
    }

    [Fact]
    public void A_negative_delta_or_rate_from_the_server_is_unknown()
    {
        var counter = PortCounter.From(500, previous: null, delta: -3, rate: -1);

        Assert.Equal(new PortCounter(500, null, null), counter);
    }

    [Fact]
    public async Task The_demo_network_reports_discards_on_an_erroring_port()
    {
        var demo = new DemoResponder();
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(demo.Connection());

        var all = await client.Ports.ListAllStatusAsync();
        var erroring = all.First(p => p.IfInErrorsRate > 0 && p.IsUp);
        var quiet = all.First(p => p.IfInErrorsRate == 0);

        var rising = (await client.Ports.GetStatisticsAsync(erroring.PortId))!;
        var steady = (await client.Ports.GetStatisticsAsync(quiet.PortId))!;

        Assert.True(rising.Discards.In.Increased);
        Assert.True(steady.Discards.IsReported);
        Assert.True(steady.Broadcast.In.Increased);
        Assert.Equal(15, steady.Multicast.In.PerSecond);
        Assert.False(steady.Discards.In.Increased);
        Assert.False(steady.Discards.Out.Increased);
        Assert.Null(await client.Ports.GetStatisticsAsync(int.MaxValue));
    }

    /// <summary>An IPortsApi written before #159, like Mobile's connection-bound one.</summary>
    private sealed class OldPorts : IPortsApi
    {
        public Task<IReadOnlyList<Port>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Port>> ListAllNamesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Port>> ListAllStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<DeviceIpAddress>> ListIpAddressesAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Port?> GetAsync(int portId, CancellationToken cancellationToken = default) => Task.FromResult<Port?>(new Port { PortId = portId, IfName = "1/1/1" });

        public Task<IReadOnlyList<Port>> FindByLearnedMacAsync(string mac, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

/// <summary>The PoE and errors graphs of one port (#159): names, routes, and empty and denied images.</summary>
public class PortPoeGraphTests
{
    [Fact]
    public void Errors_are_named_by_colour_in_26_12_order_and_the_older_one()
    {
        var older = GraphSeriesNames.Resolve("port_errors", ["#FF3300", "#FF6633", "#805080", "#C0A060"]);
        // 26.12's ErrorsGraph, checked live: both inbound, then both outbound.
        var current = GraphSeriesNames.Resolve("port_errors", ["#FF3300", "#805080", "#FF6633", "#C0A060"]);

        Assert.Equal(new[] { "Errors in", "Errors out", "Discards in", "Discards out" }, older);
        Assert.Equal(new[] { "Errors in", "Discards in", "Errors out", "Discards out" }, current);
    }

    [Fact]
    public void Errors_drawn_in_other_colours_are_not_named_by_position()
        => Assert.Null(GraphSeriesNames.Resolve("port_errors", ["#111111", "#222222", "#333333", "#444444"]));

    [Fact]
    public void PoE_is_named_in_watts_in_either_release()
    {
        var current = GraphSeriesNames.Resolve(GraphSeriesNames.PortPoeGraph, ["#CC0000", "#FFA420", "#A9A9F2", "#708090"]);
        var older = GraphSeriesNames.Resolve(GraphSeriesNames.PortPoeGraph, ["#CC0000", "#008C00", "#4096EE", "#73880A"]);

        Assert.Equal(new[] { "Consumption", "Peak", "Allocated", "Available" }, current);
        Assert.Equal(new[] { "Consumption", "Available", "Allocated", "Peak" }, older);
        Assert.True(GraphSeriesNames.Knows(GraphSeriesNames.PortPoeGraph));
    }

    [Fact]
    public void Discard_rates_join_the_errors_legend_once_read()
    {
        var port = new Port { IfInErrorsRate = 0.02, IfOutErrorsRate = 0 };
        var discards = new PortStatistics(port, new PortCounters(new PortCounter(48_213, 300, 1), new PortCounter(12, null, null) { WasReset = true }), new PortCounters(new PortCounter(900, 10, 2), PortCounter.Unreported), PortCounters.Unreported);
        string[] names = ["Errors in", "Discards in", "Errors out", "Discards out"];

        Assert.Equal(new[] { "0.02/s", "1/s", "0/s", "–" }, GraphLegend.ForPort("port_errors", names, port, discards).Select(e => e.Value));
        Assert.Equal(new[] { "0.02/s", null, "0/s", null }, GraphLegend.ForPort("port_errors", names, port).Select(e => e.Value));
        Assert.All(GraphLegend.ForPort(GraphSeriesNames.PortPoeGraph, ["Consumption", "Peak"], port, discards), e => Assert.Null(e.Value));
        Assert.Equal(new[] { "2/s", "–", "–", "–" },
            GraphLegend.ForPort("port_nupkts", ["Broadcast in", "Broadcast out", "Multicast in", "Multicast out"], port, discards).Select(e => e.Value));
    }

    [Theory]
    [InlineData("Gi1/0/5", "Gi1%2F0%2F5")]
    [InlineData("1/1/5", "1%2F1%2F5")]
    [InlineData("eth 0#1", "eth%200%231")]
    public async Task PoE_asks_for_the_port_by_its_encoded_name(string ifName, string encoded)
    {
        var server = new RawServer(_ => "<svg/>");

        await new GraphsApi(server).GetPortSvgAsync(7, ifName, GraphSeriesNames.PortPoeGraph, GraphTimeRange.LastDay, 600, 200);

        Assert.Equal($"devices/7/ports/{encoded}/port_poe?from=-1day&width=600&height=200", Assert.Single(server.Requests));
    }

    [Fact]
    public async Task A_port_without_PoE_history_is_missing_data_not_a_failure()
    {
        var server = new RawServer(_ => throw new LibreNmsApiException("Graph failed", HttpStatusCode.InternalServerError, "No Data files"));

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(
            () => new GraphsApi(server).GetPortSvgAsync(7, "1/1/5", GraphSeriesNames.PortPoeGraph, GraphTimeRange.LastDay, 600, 200));

        Assert.True(GraphImages.IsMissingData(ex));
        Assert.False(GraphImages.IsMissingData(new LibreNmsApiException("x", HttpStatusCode.InternalServerError, "Something else")));
        Assert.False(GraphImages.IsMissingData(new LibreNmsApiException("x", HttpStatusCode.NotFound, "No Data files")));
    }

    [Fact]
    public async Task A_denied_PoE_image_is_a_403()
    {
        const string denied = "<svg><foreignObject><div>No Authorization</div></foreignObject></svg>";
        var server = new RawServer(_ => denied);

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(
            () => new GraphsApi(server).GetPortSvgAsync(7, "1/1/5", GraphSeriesNames.PortPoeGraph, GraphTimeRange.LastDay, 600, 200));

        Assert.True(ex.IsPermissionDenied);
    }

    [Fact]
    public void The_demo_network_has_no_PoE_history()
    {
        var answer = new DemoResponder().Respond("GET", "/api/v0/devices/1/ports/Te1%2F0%2F1/port_poe?from=-1d");

        Assert.Equal(500, answer.Status);
        using var body = JsonDocument.Parse(answer.Body);
        Assert.Equal("No Data files", body.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_transport_keeps_why_a_graph_could_not_be_drawn()
    {
        var demo = new DemoResponder();
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(demo.Connection());

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(
            () => client.Graphs.GetPortSvgAsync(demo.FeaturedDeviceId, "1/1/5", GraphSeriesNames.PortPoeGraph, GraphTimeRange.LastDay, 600, 200));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Equal("No Data files", ex.ServerMessage);
        Assert.True(GraphImages.IsMissingData(ex));
    }

    private sealed class RawServer(Func<string, string> answer) : ILibreNmsTransport
    {
        public List<string> Requests { get; } = new();

        public LibreNmsConnection? Connection { get; } = new(new Uri("https://nms.example.net/"), "token");

        public ApiPermissions? Permissions => null;

        public Task<JsonDocument> SendAsync(HttpMethod method, string relativeUrl, object? body = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<T>> GetCollectionAsync<T>(string relativeUrl, string collectionProperty, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string> SendRawAsync(string relativeUrl, CancellationToken cancellationToken = default)
        {
            Requests.Add(relativeUrl);
            return Task.FromResult(answer(relativeUrl));
        }
    }
}
